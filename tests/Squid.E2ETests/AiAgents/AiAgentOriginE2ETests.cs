using System.Net;
using System.Net.Http;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Persistence.Entities.Events;
using Squid.Core.Services.DataSeeding;
using Squid.Core.Services.Teams;
using Squid.E2ETests.Authentication;
using Squid.E2ETests.Infrastructure;
using Squid.Message.Commands.Account;
using Squid.Message.Enums.Account;
using Squid.Message.Enums.AiAgents;
using Squid.Message.Enums.Events;
using Squid.Message.Models.Deployments.ProjectGroup;
using Xunit;

namespace Squid.E2ETests.AiAgents;

/// <summary>
/// High fidelity: the production API host (API-key and JWT authentication with the real Redis cache, canonical routes, the mediator pipeline with
/// authorization and validation, EF SaveChanges document audit) on a TestServer over a real, isolated Postgres database. Keys are created through
/// <c>POST api/v2/users/me/api-keys</c> exactly as a person or an agent would; a state-changing call (creating a project group) is then made with each
/// credential and the <c>origin</c> of the audit event it wrote is read from the database (the event API does not show it yet).
/// </summary>
[Trait("Category", "AiAgentE2E")]
public class AiAgentOriginE2ETests : IClassFixture<ApiHostE2EFixture<AiAgentOriginE2ETests>>
{
    private const string Password = "123456";

    private readonly ApiHostE2EFixture<AiAgentOriginE2ETests> _fixture;

    public AiAgentOriginE2ETests(ApiHostE2EFixture<AiAgentOriginE2ETests> fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task AiAgentKey_IsCreated_Authenticates_AndItsWritesAreRecordedAsComingFromAnAiAgent()
    {
        var person = await CreateAdministratorAsync();

        var created = await CreateKeyAsync(jwt: person.Jwt, apiKey: null, kind: (int)ApiKeyKind.AiAgent);

        created.Status.ShouldBe(HttpStatusCode.OK, created.Raw);
        created.Body["data"]!["kind"]!.GetValue<int>().ShouldBe((int)ApiKeyKind.AiAgent);
        (await StoredKindAsync(created.Body["data"]!["id"]!.GetValue<int>())).ShouldBe(ApiKeyKind.AiAgent);
        (await OriginOfAWriteAsync(jwt: null, apiKey: created.Body["data"]!["apiKey"]!.GetValue<string>())).ShouldBe(CallerOrigin.AiAgentKey);
    }

    [Fact]
    public async Task AiAgentKeyPresentedTogetherWithAJwt_IsStillAnAiAgentCall()
    {
        var person = await CreateAdministratorAsync();
        var agentKey = (await CreateKeyAsync(jwt: person.Jwt, apiKey: null, kind: (int)ApiKeyKind.AiAgent)).Body["data"]!["apiKey"]!.GetValue<string>();

        (await OriginOfAWriteAsync(jwt: person.Jwt, apiKey: agentKey)).ShouldBe(CallerOrigin.AiAgentKey, "the API key is the primary identity when both authenticate");
    }

    [Theory]
    [InlineData(Credential.Jwt)]
    [InlineData(Credential.UserKeyWithoutKind)]
    [InlineData(Credential.UserKeyAskedForExplicitly)]
    [InlineData(Credential.JwtAndUserKey)]
    [InlineData(Credential.BootstrapKey)]
    public async Task ExistingCallers_AreNotAiAgents(Credential credential)
    {
        var person = await CreateAdministratorAsync();
        var (jwt, apiKey) = await CredentialsAsync(person, credential);

        (await OriginOfAWriteAsync(jwt, apiKey)).ShouldBe(CallerOrigin.None);
    }

    [Fact]
    public async Task KeyCreatedWithoutAKind_AnswersExactlyAsBefore_AsAUserKey()
    {
        var person = await CreateAdministratorAsync();

        var created = await CreateKeyAsync(jwt: person.Jwt, apiKey: null, kind: null);

        created.Status.ShouldBe(HttpStatusCode.OK, created.Raw);
        created.Body["data"]!["kind"]!.GetValue<int>().ShouldBe((int)ApiKeyKind.User);
        string[] shape = ["apiKey", "createdDate", "expiresAt", "hint", "id", "isExpired", "kind", "lastUsedAt", "ownerDisplayName", "ownerIsServiceAccount", "ownerUserId", "purpose"];
        created.Body["data"]!.AsObject().Select(p => p.Key).Order(StringComparer.Ordinal).ToArray().ShouldBe(shape, customMessage: "the create response keeps its shape");
    }

    [Fact]
    public async Task AskingForABootstrapKey_IsABadRequest_AndCreatesNothing()
    {
        var person = await CreateAdministratorAsync();

        var refused = await CreateKeyAsync(jwt: person.Jwt, apiKey: null, kind: (int)ApiKeyKind.Bootstrap);

        refused.Status.ShouldBe(HttpStatusCode.BadRequest, refused.Raw);
        (await _fixture.Run<IRepository, int>(r => r.QueryNoTracking<UserAccountApiKey>(k => k.UserAccountId == person.UserId).CountAsync())).ShouldBe(0);
    }

    [Theory]
    [InlineData(null)]
    [InlineData((int)ApiKeyKind.User)]
    [InlineData((int)ApiKeyKind.AiAgent)]
    public async Task AnAiAgent_CanOnlyMintAiAgentKeys_WhateverKindItAsksFor(int? requested)
    {
        var person = await CreateAdministratorAsync();
        var agentKey = (await CreateKeyAsync(jwt: person.Jwt, apiKey: null, kind: (int)ApiKeyKind.AiAgent)).Body["data"]!["apiKey"]!.GetValue<string>();

        var minted = await CreateKeyAsync(jwt: null, apiKey: agentKey, kind: requested);

        minted.Status.ShouldBe(HttpStatusCode.OK, minted.Raw);
        minted.Body["data"]!["kind"]!.GetValue<int>().ShouldBe((int)ApiKeyKind.AiAgent);
        (await OriginOfAWriteAsync(jwt: null, apiKey: minted.Body["data"]!["apiKey"]!.GetValue<string>())).ShouldBe(CallerOrigin.AiAgentKey, "a key an agent minted for itself must still be recognised as an agent");
    }

    public enum Credential
    {
        Jwt,
        UserKeyWithoutKind,
        UserKeyAskedForExplicitly,
        JwtAndUserKey,
        BootstrapKey
    }

    private sealed record Person(int UserId, string Jwt);

    private sealed record Sent(HttpStatusCode Status, JsonNode Body, string Raw);

    private async Task<(string Jwt, string ApiKey)> CredentialsAsync(Person person, Credential credential) => credential switch
    {
        Credential.Jwt => (person.Jwt, null),
        Credential.UserKeyWithoutKind => (null, await RawKeyAsync(person, null)),
        Credential.UserKeyAskedForExplicitly => (null, await RawKeyAsync(person, (int)ApiKeyKind.User)),
        Credential.JwtAndUserKey => (person.Jwt, await RawKeyAsync(person, null)),
        Credential.BootstrapKey => (null, await BootstrapKeyHeldByAnAdministratorAsync(person)),
        _ => throw new ArgumentOutOfRangeException(nameof(credential))
    };

    private async Task<string> RawKeyAsync(Person person, int? kind) => (await CreateKeyAsync(jwt: person.Jwt, apiKey: null, kind: kind)).Body["data"]!["apiKey"]!.GetValue<string>();

    /// <summary>The kind is what makes a key a bootstrap key; the row is re-kinded so the caller still has the administrator's permissions to write.</summary>
    private async Task<string> BootstrapKeyHeldByAnAdministratorAsync(Person person)
    {
        var created = await CreateKeyAsync(jwt: person.Jwt, apiKey: null, kind: null);
        var id = created.Body["data"]!["id"]!.GetValue<int>();

        await _fixture.Run<IRepository>(r => r.ExecuteUpdateAsync<UserAccountApiKey>(k => k.Id == id, s => s.SetProperty(k => k.Kind, ApiKeyKind.Bootstrap)));

        return created.Body["data"]!["apiKey"]!.GetValue<string>();
    }

    private async Task<Sent> CreateKeyAsync(string jwt, string apiKey, int? kind)
    {
        var body = new JsonObject { ["purpose"] = $"origin e2e {Guid.NewGuid():N}" };

        if (kind.HasValue) body["kind"] = kind.Value;

        using var response = await _fixture.Client.SendAsync(new ApiCall(HttpMethod.Post, "/api/v2/users/me/api-keys") { Jwt = jwt, ApiKey = apiKey, Body = body }.ToRequest());
        var raw = await response.Content.ReadAsStringAsync();

        return new Sent(response.StatusCode, JsonNode.Parse(raw), raw);
    }

    private Task<ApiKeyKind> StoredKindAsync(int keyId) => _fixture.Run<IRepository, ApiKeyKind>(async r => (await r.FirstOrDefaultAsync<UserAccountApiKey>(k => k.Id == keyId)).Kind);

    /// <summary>Creates a project group with the given credentials and returns the origin recorded on its creation event.</summary>
    private async Task<CallerOrigin?> OriginOfAWriteAsync(string jwt, string apiKey)
    {
        var spaceId = await DefaultSpaceIdAsync();
        var name = $"origin-{Guid.NewGuid():N}";
        var body = new { ProjectGroup = new CreateOrUpdateProjectGroupModel { Name = name, Slug = name, Description = "", SpaceId = spaceId } };

        var response = await new ApiCall(HttpMethod.Post, "/api/project-groups/create") { Jwt = jwt, ApiKey = apiKey, SpaceId = spaceId, Body = body }.SendAsync<ProjectGroupDto>(_fixture.Client);

        response.Data.ShouldNotBeNull(customMessage: $"project group creation was not accepted: {response.Code} {response.Msg}");

        var created = await _fixture.Run<IRepository, List<Event>>(r => r.QueryNoTracking<Event>(e => e.SpaceId == spaceId && e.Category == EventCategory.DocumentCreated && e.DocumentId == response.Data.Id).ToListAsync());

        return created.Single(e => e.ReferencesJson.Contains(name)).Origin;
    }

    /// <summary>A fresh user in the seeded administrators team (Space Owner of the default space), with a JWT.</summary>
    private async Task<Person> CreateAdministratorAsync()
    {
        var userName = $"origin-{Guid.NewGuid():N}";
        var user = await _fixture.CreateUserAsync(userName, Password);

        await _fixture.Run<ITeamDataProvider>(teams => JoinAdministratorsAsync(teams, user.UserAccount.Id));

        return new Person(user.UserAccount.Id, (await _fixture.LoginAsync(userName, Password)).AccessToken);
    }

    private static async Task JoinAdministratorsAsync(ITeamDataProvider teams, int userId)
    {
        var administrators = (await teams.GetAllBySpaceAsync(0)).Single(t => t.Name == BuiltInTeamNames.Administrators);

        await teams.AddMemberAsync(new TeamMember { TeamId = administrators.Id, UserId = userId });
    }

    private Task<int> DefaultSpaceIdAsync() => _fixture.Run<IRepository, int>(async repository => (await repository.FirstOrDefaultAsync<Space>(s => s.IsDefault)).Id);
}
