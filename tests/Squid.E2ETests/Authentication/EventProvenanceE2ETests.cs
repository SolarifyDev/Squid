using System.Net.Http;
using Autofac;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DataSeeding;
using Squid.Core.Services.Teams;
using Squid.E2ETests.Infrastructure;
using Squid.Message.Commands.Account;
using Squid.Message.Enums.Events;
using Squid.Message.Models.Deployments.ProjectGroup;
using Squid.Message.Requests.Events;
using Xunit;

namespace Squid.E2ETests.Authentication;

/// <summary>
/// High fidelity: the production API host (authentication handlers, authorization policy, mediator pipeline, EF SaveChanges document audit)
/// on a TestServer over a real, isolated Postgres database and real Redis. A state-changing call (creating a project group) is made with each
/// kind of credential and the resulting audit event is read back through <c>GET api/events/list</c>, so the whole chain — handler claims →
/// principal merge → provenance accessor → SaveChanges audit → schema → read-side mapping — is exercised with no part replaced.
/// </summary>
[Trait("Category", "E2E")]
public class EventProvenanceE2ETests : IClassFixture<ApiHostE2EFixture<EventProvenanceE2ETests>>
{
    private const string Password = "123456";
    private const string Client = "provenance-e2e/1.0 (+https://example.invalid)";

    private readonly ApiHostE2EFixture<EventProvenanceE2ETests> _fixture;

    public EventProvenanceE2ETests(ApiHostE2EFixture<EventProvenanceE2ETests> fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task ApiKeyCall_RecordsApiKey_TheKeyId_AndTheClient()
    {
        var actor = await CreateAdministratorAsync();

        var created = await CreateProjectGroupAsync(actor with { Jwt = null }, actor);

        created.EstablishedWith.ShouldBe((int)EventIdentityEstablishedWith.ApiKey);
        created.ApiKeyId.ShouldBe(actor.ApiKeyId);
        created.ApiKeyHint.ShouldBe(actor.ApiKey[..8], customMessage: "the hint shown for a new-format key is API- plus four characters");
        created.UserAgent.ShouldBe(Client);
        created.UserId.ShouldBe(actor.UserId);
    }

    [Fact]
    public async Task JwtCall_RecordsSessionCookie_WithoutAKey()
    {
        var actor = await CreateAdministratorAsync();

        var created = await CreateProjectGroupAsync(actor with { ApiKey = null }, actor);

        created.EstablishedWith.ShouldBe((int)EventIdentityEstablishedWith.SessionCookie);
        created.ApiKeyId.ShouldBeNull();
        created.ApiKeyHint.ShouldBeNull();
        created.UserAgent.ShouldBe(Client);
        created.UserId.ShouldBe(actor.UserId);
    }

    [Fact]
    public async Task JwtAndApiKeyOfDifferentUsers_ProvenanceAndActorBothReportTheApiKey()
    {
        var jwtUser = await CreateAdministratorAsync();
        var keyUser = await CreateAdministratorAsync();

        var created = await CreateProjectGroupAsync(new Actor(0, jwtUser.Jwt, keyUser.ApiKey, keyUser.ApiKeyId), jwtUser);

        created.EstablishedWith.ShouldBe((int)EventIdentityEstablishedWith.ApiKey, customMessage: "the policy merges the API-key identity in front of the JWT one, so it is the actor");
        created.ApiKeyId.ShouldBe(keyUser.ApiKeyId);
        created.UserId.ShouldBe(keyUser.UserId, customMessage: "the recorded user (ICurrentUser) must be the owner of the key the provenance names");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ValidJwtWithARejectedApiKey_StillAuthenticatesAsTheJwtUser(bool expiredRatherThanDisabled)
    {
        var actor = await CreateAdministratorAsync();
        var rejectedKey = expiredRatherThanDisabled ? await CreateExpiredKeyAsync(actor) : _fixture.Credentials.DisabledApiKey;

        var created = await CreateProjectGroupAsync(actor with { ApiKey = rejectedKey }, actor);

        created.EstablishedWith.ShouldBe((int)EventIdentityEstablishedWith.SessionCookie);
        created.ApiKeyId.ShouldBeNull();
        created.UserId.ShouldBe(actor.UserId);
    }

    [Fact]
    public async Task InternalWrite_OutsideARequest_RecordsServer()
    {
        var name = $"internal-{Guid.NewGuid():N}";
        var spaceId = await DefaultSpaceIdAsync();

        await SaveProjectGroupAsInternalJobAsync(name, spaceId);

        var created = await FindCreatedEventAsync(await CreateAdministratorAsync(), spaceId, name);

        created.EstablishedWith.ShouldBe((int)EventIdentityEstablishedWith.Server);
        created.ApiKeyId.ShouldBeNull();
        created.UserAgent.ShouldBeNull();
        created.Username.ShouldBe("system");
    }

    private sealed record Actor(int UserId, string Jwt, string ApiKey, int ApiKeyId);

    /// <summary>Creates a project group as <paramref name="caller"/> (whichever credentials it carries) and reads its event back as <paramref name="reader"/>.</summary>
    private async Task<EventDto> CreateProjectGroupAsync(Actor caller, Actor reader)
    {
        var spaceId = await DefaultSpaceIdAsync();
        var name = $"provenance-{Guid.NewGuid():N}";
        var body = new { ProjectGroup = new CreateOrUpdateProjectGroupModel { Name = name, Slug = name, Description = "", SpaceId = spaceId } };

        var response = await new ApiCall(HttpMethod.Post, "/api/project-groups/create") { Jwt = caller.Jwt, ApiKey = caller.ApiKey, UserAgent = Client, SpaceId = spaceId, Body = body }.SendAsync<ProjectGroupDto>(_fixture.Client);

        response.Data.ShouldNotBeNull(customMessage: $"project group creation was not accepted: {response.Code} {response.Msg}");

        return await FindCreatedEventAsync(reader, spaceId, name);
    }

    private async Task<EventDto> FindCreatedEventAsync(Actor reader, int spaceId, string name)
    {
        var page = await new ApiCall(HttpMethod.Get, $"/api/events/list?spaceId={spaceId}&documentType=ProjectGroup&take=100") { Jwt = reader.Jwt, SpaceId = spaceId }.SendAsync<GetEventsResponseData>(_fixture.Client);

        return page.Data.Events.Single(e => e.Category == (int)EventCategory.DocumentCreated && e.ReferencesJson.Contains(name));
    }

    /// <summary>A fresh user in the seeded administrators team (Space Owner of the default space), with a JWT and a key created through the API.</summary>
    private async Task<Actor> CreateAdministratorAsync()
    {
        var userName = $"provenance-{Guid.NewGuid():N}";
        var user = await _fixture.CreateUserAsync(userName, Password);

        await _fixture.Run<ITeamDataProvider>(teams => JoinAdministratorsAsync(teams, user.UserAccount.Id));

        var jwt = (await _fixture.LoginAsync(userName, Password)).AccessToken;
        var key = await new ApiCall(HttpMethod.Post, "/auth/api-keys") { Jwt = jwt, Body = new CreateApiKeyCommand { Description = "provenance e2e" } }.SendAsync<CreateApiKeyResponseData>(_fixture.Client);

        return new Actor(user.UserAccount.Id, jwt, key.Data.ApiKey, key.Data.Id);
    }

    private static async Task JoinAdministratorsAsync(ITeamDataProvider teams, int userId)
    {
        var administrators = (await teams.GetAllSystemTeamsAsync()).Single(t => t.Name == BuiltInTeamNames.Administrators);

        await teams.AddMemberAsync(new TeamMember { TeamId = administrators.Id, UserId = userId });
    }

    private async Task<string> CreateExpiredKeyAsync(Actor owner)
    {
        var key = await new ApiCall(HttpMethod.Post, "/auth/api-keys") { Jwt = owner.Jwt, Body = new CreateApiKeyCommand { Description = "expires", ExpiresInDays = 1 } }.SendAsync<CreateApiKeyResponseData>(_fixture.Client);

        await _fixture.Run<IRepository>(repository => repository.ExecuteUpdateAsync<UserAccountApiKey>(k => k.Id == key.Data.Id, s => s.SetProperty(k => k.ExpiresAt, DateTimeOffset.UtcNow.AddMinutes(-1))));

        return key.Data.ApiKey;
    }

    private Task<int> DefaultSpaceIdAsync() => _fixture.Run<IRepository, int>(async repository => (await repository.FirstOrDefaultAsync<Space>(s => s.IsDefault)).Id);

    /// <summary>What a recurring job does: a lifetime scope of the API host's own container, with no HTTP request around it.</summary>
    private async Task SaveProjectGroupAsInternalJobAsync(string name, int spaceId)
    {
        await using var scope = _fixture.Services.GetRequiredService<ILifetimeScope>().BeginLifetimeScope();

        await scope.Resolve<IRepository>().InsertAsync(new ProjectGroup { Name = name, Slug = name, Description = "", SpaceId = spaceId });
        await scope.Resolve<IUnitOfWork>().SaveChangesAsync();
    }
}
