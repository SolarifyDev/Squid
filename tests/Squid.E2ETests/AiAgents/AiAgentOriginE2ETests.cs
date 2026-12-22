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
using Squid.Message.Enums.Account;
using Squid.Message.Enums.AiAgents;
using Squid.Message.Enums.Events;
using Squid.Message.Models.Deployments.ProjectGroup;
using Xunit;

namespace Squid.E2ETests.AiAgents;

/// <summary>API keys are seeded through the account service because their HTTP management routes are disabled. This verifies that existing keys still authenticate and their writes retain the correct origin.</summary>
[Trait("Category", "AiAgentE2E")]
public class AiAgentOriginE2ETests : IClassFixture<ApiHostE2EFixture<AiAgentOriginE2ETests>>
{
    private const string Password = "123456";

    private readonly ApiHostE2EFixture<AiAgentOriginE2ETests> _fixture;

    public AiAgentOriginE2ETests(ApiHostE2EFixture<AiAgentOriginE2ETests> fixture) => _fixture = fixture;

    [Fact]
    public async Task AiAgentKey_Authenticates_AndItsWritesAreRecordedAsComingFromAnAiAgent()
    {
        var person = await CreateAdministratorAsync();
        var agentKey = await CreateKeyAsync(person, ApiKeyKind.AiAgent);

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

    [Fact]
    public async Task JwtAndExistingCallers_AreNotAiAgents()
    {
        var person = await CreateAdministratorAsync();

        (await OriginOfAWriteAsync(jwt: person.Jwt, apiKey: null)).ShouldBe(CallerOrigin.None);
        (await OriginOfAWriteAsync(jwt: null, apiKey: (await CreateKeyAsync(person, ApiKeyKind.User)).ApiKey)).ShouldBe(CallerOrigin.None);
        (await OriginOfAWriteAsync(jwt: person.Jwt, apiKey: (await CreateKeyAsync(person, ApiKeyKind.User)).ApiKey)).ShouldBe(CallerOrigin.None);
        (await OriginOfAWriteAsync(jwt: null, apiKey: await BootstrapKeyHeldByAnAdministratorAsync(person))).ShouldBe(CallerOrigin.None);
    }

    [Fact]
    public async Task AKeyCreatedWithoutAnExplicitKind_IsAUserKey()
    {
        var person = await CreateAdministratorAsync();
        var key = await _fixture.CreateApiKeyAsync(person.Jwt, $"origin e2e {Guid.NewGuid():N}");

        (await StoredKindAsync(key.Id)).ShouldBe(ApiKeyKind.User);
    }

    private sealed record Person(int UserId, string Jwt);

    private Task<Squid.Message.Commands.Account.CreateApiKeyResponseData> CreateKeyAsync(Person person, ApiKeyKind kind) =>
        _fixture.CreateApiKeyAsync(person.Jwt, $"origin e2e {Guid.NewGuid():N}", kind);

    /// <summary>The kind is what makes a key a bootstrap key; the row is re-kinded so the caller still has the administrator's permissions to write.</summary>
    private async Task<string> BootstrapKeyHeldByAnAdministratorAsync(Person person)
    {
        var created = await CreateKeyAsync(person, ApiKeyKind.User);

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
