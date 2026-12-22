using Microsoft.EntityFrameworkCore;
using Shouldly;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Persistence.Entities.Events;
using Squid.Core.Services.Account.ApiKeys;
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

/// <summary>Keys seeded through the account service still authenticate and their writes retain the correct origin.</summary>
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
    public async Task AiAgentKey_Authenticates_AndItsWritesAreRecordedAsComingFromAnAiAgent()
    {
        var person = await CreateAdministratorAsync();
        var agentKey = await CreateKeyAsync(person, ApiKeyKind.AiAgent);

        agentKey.Kind.ShouldBe(ApiKeyKind.AiAgent);
        (await StoredKindAsync(agentKey.Id)).ShouldBe(ApiKeyKind.AiAgent);
        (await OriginOfAWriteAsync(jwt: null, apiKey: agentKey.ApiKey)).ShouldBe(CallerOrigin.AiAgentKey);
    }

    [Fact]
    public async Task AiAgentKeyPresentedTogetherWithAJwt_IsStillAnAiAgentCall()
    {
        var person = await CreateAdministratorAsync();
        var agentKey = await CreateKeyAsync(person, ApiKeyKind.AiAgent);

        (await OriginOfAWriteAsync(jwt: person.Jwt, apiKey: agentKey.ApiKey)).ShouldBe(CallerOrigin.AiAgentKey, "the API key is the primary identity when both authenticate");
    }

    [Theory]
    [InlineData(ApiKeyKind.AiAgent, CallerOrigin.AiAgentKey)]
    [InlineData(ApiKeyKind.User, CallerOrigin.None)]
    public async Task KeySentAsBearer_HasTheSameOriginAsInTheHeader(ApiKeyKind kind, CallerOrigin expected)
    {
        var person = await CreateAdministratorAsync();
        var key = await CreateKeyAsync(person, kind);

        (await OriginOfAWriteAsync(jwt: null, apiKey: null, bearerApiKey: key.ApiKey)).ShouldBe(expected);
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
    public async Task AKeyCreatedWithoutAnExplicitKind_IsAUserKey()
    {
        var person = await CreateAdministratorAsync();
        var key = await CreateKeyAsync(person);

        key.Kind.ShouldBe(ApiKeyKind.User);
        (await StoredKindAsync(key.Id)).ShouldBe(ApiKeyKind.User);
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

    private async Task<(string Jwt, string ApiKey)> CredentialsAsync(Person person, Credential credential) => credential switch
    {
        Credential.Jwt => (person.Jwt, null),
        Credential.UserKeyWithoutKind => (null, (await CreateKeyAsync(person)).ApiKey),
        Credential.UserKeyAskedForExplicitly => (null, (await CreateKeyAsync(person, ApiKeyKind.User)).ApiKey),
        Credential.JwtAndUserKey => (person.Jwt, (await CreateKeyAsync(person)).ApiKey),
        Credential.BootstrapKey => (null, await BootstrapKeyHeldByAnAdministratorAsync(person)),
        _ => throw new ArgumentOutOfRangeException(nameof(credential))
    };

    private Task<CreateUserApiKeyResponseData> CreateKeyAsync(Person person, ApiKeyKind? kind = null) =>
        _fixture.Run<IApiKeyManagementService, CreateUserApiKeyResponseData>(service => service.CreateForUserAsync(
            person.UserId, person.UserId, new CreateUserApiKeyCommand { Purpose = $"origin e2e {Guid.NewGuid():N}", Kind = kind }));

    /// <summary>The kind is what makes a key a bootstrap key; the row is re-kinded so the caller still has the administrator's permissions to write.</summary>
    private async Task<string> BootstrapKeyHeldByAnAdministratorAsync(Person person)
    {
        var created = await CreateKeyAsync(person);

        await _fixture.Run<IRepository>(r => r.ExecuteUpdateAsync<UserAccountApiKey>(k => k.Id == created.Id, s => s.SetProperty(k => k.Kind, ApiKeyKind.Bootstrap)));

        return created.ApiKey;
    }

    private Task<ApiKeyKind> StoredKindAsync(int keyId) => _fixture.Run<IRepository, ApiKeyKind>(async r => (await r.FirstOrDefaultAsync<UserAccountApiKey>(k => k.Id == keyId)).Kind);

    /// <summary>Creates a project group with the given credentials and returns the origin recorded on its creation event.</summary>
    private async Task<CallerOrigin?> OriginOfAWriteAsync(string jwt, string apiKey, string bearerApiKey = null)
    {
        var spaceId = await DefaultSpaceIdAsync();
        var name = $"origin-{Guid.NewGuid():N}";
        var body = new { ProjectGroup = new CreateOrUpdateProjectGroupModel { Name = name, Slug = name, Description = "", SpaceId = spaceId } };

        // An AI agent's direct change needs an Idempotency-Key; for anyone else the key only makes a retry safe.
        var response = await new ApiCall(HttpMethod.Post, "/api/project-groups/create") { Jwt = jwt, ApiKey = apiKey, BearerApiKey = bearerApiKey, SpaceId = spaceId, Body = body, IdempotencyKey = $"origin-{Guid.NewGuid():N}" }.SendAsync<ProjectGroupDto>(_fixture.Client);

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
