using System.Net;
using Shouldly;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Authorization;
using Squid.Core.Services.DataSeeding;
using Squid.Core.Services.Teams;
using Squid.E2ETests.Infrastructure;
using Squid.E2ETests.Routing;
using Squid.Message.Enums;
using Xunit;

namespace Squid.E2ETests.Authentication;

/// <summary>
/// High fidelity: the production API host on a TestServer over a real, isolated Postgres database, driving the real mediator pipeline, space
/// membership, authorization middleware, team and role-assignment resolvers and the process-wide space cache, through the legacy and the
/// canonical (<c>api/v2</c>) team routes with a JWT and an API key. Spaces are seeded the way <c>SpaceService</c> and the data seeders make
/// them: a space's owners team is a built-in team of no space that the space names as its <c>OwnerTeamId</c> and that holds Space Owner in it.
/// The owners of a space change its owners team exactly as an administrator does; another space's owners team is answered as if it did not
/// exist; the administrators team, which a seeded install makes the default space's owners team and which holds System Administrator without
/// a space, stays a system team that the default space's other owners cannot change; and an owners team given a system-level role is refused
/// to its space's owners at once, however often it was used before.
/// </summary>
[Trait("Category", "E2E")]
public class OwnersTeamChangeApiE2ETests : IClassFixture<ApiHostE2EFixture<OwnersTeamChangeApiE2ETests>>, IAsyncLifetime
{
    private sealed record OwnedSpace(int SpaceId, int TeamId, int AssignmentId, int MemberId, RoutingCaller Owner);

    private readonly ApiHostE2EFixture<OwnersTeamChangeApiE2ETests> _fixture;

    private RoutingCaller _administrator;
    private int _newcomerId;
    private int _projectViewerRoleId;

    // Each space here is a new one without projects.
    private const int NoSuchProjectId = 987654;

    public OwnersTeamChangeApiE2ETests(ApiHostE2EFixture<OwnersTeamChangeApiE2ETests> fixture)
    {
        _fixture = fixture;
    }

    public async Task InitializeAsync()
    {
        _administrator = await IdentityTestUsers.CreateAdministratorAsync(_fixture, $"admin-{Guid.NewGuid():N}");
        _newcomerId = (await _fixture.CreateUserAsync($"newcomer-{Guid.NewGuid():N}", IdentityTestUsers.Password)).UserAccount.Id;

        await _fixture.Run<IUserRoleDataProvider>(async roles => _projectViewerRoleId = (await roles.GetByNameAsync(BuiltInRoles.ProjectViewer.Name)).Id);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    public static IEnumerable<object[]> EveryChange() => TeamChangeAttempts.EveryChange();

    // Renaming or deleting a built-in team is refused by the handler, for an administrator as for an owner, exactly as before.
    [Theory]
    [MemberData(nameof(EveryChange))]
    public async Task SpaceOwner_ChangesItsOwnersTeam_ExactlyAsAnAdministratorDoes(TeamChange change, bool canonical, Credential credential)
    {
        var own = await SeedOwnedSpaceAsync(withSystemRole: false);
        var twin = await SeedOwnedSpaceAsync(withSystemRole: false);

        var byOwner = await AttemptOn(own, change, canonical).SendAsync(own.Owner, _fixture.Client, credential, own.SpaceId);
        var byAdministrator = await AttemptOn(twin, change, canonical).SendAsync(_administrator, _fixture.Client, credential, twin.SpaceId);

        byOwner.Status.ShouldBe(byAdministrator.Status, byOwner.Raw);
        byOwner.Code.ShouldBe(byAdministrator.Code, byOwner.Raw);
        byOwner.Body!["msg"]!.GetValue<string>().ShouldBe(byAdministrator.Body!["msg"]!.GetValue<string>());
        if (change is not (TeamChange.Rename or TeamChange.Delete)) byOwner.Code.ShouldBe(200, byOwner.Raw);
    }

    [Theory]
    [MemberData(nameof(EveryChange))]
    public async Task SpaceOwner_IsAnsweredNotFound_OnAnotherSpacesOwnersTeam(TeamChange change, bool canonical, Credential credential)
    {
        var own = await SeedOwnedSpaceAsync(withSystemRole: false);
        var other = await SeedOwnedSpaceAsync(withSystemRole: false);

        var answer = await AttemptOn(other, change, canonical).SendAsync(own.Owner, _fixture.Client, credential, own.SpaceId);

        answer.Status.ShouldBe(canonical ? HttpStatusCode.NotFound : HttpStatusCode.OK, answer.Raw);
        answer.Code.ShouldBe(404, answer.Raw);
        await ShouldBeUnchangedAsync(other);
    }

    /// <summary>The seeded shape: the default space's owners team is the administrators team, which holds System Administrator without a space.</summary>
    [Theory]
    [MemberData(nameof(EveryChange))]
    public async Task OtherOwnerOfTheDefaultSpace_CannotChangeTheAdministratorsTeam(TeamChange change, bool canonical, Credential credential)
    {
        var administrators = await SeedOwnedSpaceAsync(withSystemRole: true);
        var otherOwner = await SpaceTeamOwnerAsync(administrators.SpaceId);

        var answer = await AttemptOn(administrators, change, canonical).SendAsync(otherOwner, _fixture.Client, credential, administrators.SpaceId);

        ShouldBeDenied(answer, canonical, $"{change} on the administrators team");
        await ShouldBeUnchangedAsync(administrators);
    }

    [Theory]
    [InlineData(false, Credential.Jwt)]
    [InlineData(false, Credential.ApiKey)]
    [InlineData(true, Credential.Jwt)]
    [InlineData(true, Credential.ApiKey)]
    public async Task OwnersTeam_GivenASystemLevelRole_IsRefusedToItsSpaceOwners_Immediately(bool canonical, Credential credential)
    {
        var own = await SeedOwnedSpaceAsync(withSystemRole: false);

        var before = await AttemptOn(own, TeamChange.AddMember, canonical).SendAsync(own.Owner, _fixture.Client, credential, own.SpaceId);
        await GrantSystemLevelRoleAsync(own.TeamId);
        var after = await AttemptOn(own, TeamChange.RemoveMember, canonical).SendAsync(own.Owner, _fixture.Client, credential, own.SpaceId);

        before.Code.ShouldBe(200, before.Raw);
        ShouldBeDenied(after, canonical, "remove a member after the team was given a system-level role");
    }

    /// <summary>
    /// An owners team belongs to the space it owns, so naming no space (which would assign the role at system level and make the team a
    /// system team its members hold system-level rights through) is refused as for any space team; an administrator still may.
    /// </summary>
    [Theory]
    [InlineData(false, Credential.Jwt)]
    [InlineData(false, Credential.ApiKey)]
    [InlineData(true, Credential.Jwt)]
    [InlineData(true, Credential.ApiKey)]
    public async Task SpaceOwner_CannotAssignASystemLevelRoleToItsOwnersTeam(bool canonical, Credential credential)
    {
        var own = await SeedOwnedSpaceAsync(withSystemRole: false);
        var twin = await SeedOwnedSpaceAsync(withSystemRole: false);
        var systemCompatibleRole = await TaskViewerRoleAsync();
        var attempt = TeamChangeAttempts.For(own.TeamId, new TeamChangeSubject(own.AssignmentId, own.MemberId, _newcomerId, systemCompatibleRole, NoSuchProjectId), TeamChange.AssignRole, canonical);
        var byAdministrator = TeamChangeAttempts.For(twin.TeamId, new TeamChangeSubject(twin.AssignmentId, twin.MemberId, _newcomerId, systemCompatibleRole, NoSuchProjectId), TeamChange.AssignRole, canonical);

        var answer = await own.Owner.SendAsync(_fixture.Client, credential, attempt.Method, attempt.Path, attempt.Body, spaceId: null);
        var allowed = await _administrator.SendAsync(_fixture.Client, credential, byAdministrator.Method, byAdministrator.Path, byAdministrator.Body, spaceId: null);

        answer.Status.ShouldBe(canonical ? HttpStatusCode.BadRequest : HttpStatusCode.OK, answer.Raw);
        answer.Code.ShouldBe(400, answer.Raw);
        (await _fixture.Run<IScopedUserRoleDataProvider, List<ScopedUserRole>>(scopedRoles => scopedRoles.GetByTeamIdsAsync([own.TeamId]))).ShouldNotContain(a => a.SpaceId == null);
        allowed.Code.ShouldBe(200, allowed.Raw);
    }

    // ── Requests ─────────────────────────────────────────────────────────────────────────────────

    private TeamChangeAttempt AttemptOn(OwnedSpace space, TeamChange change, bool canonical) => TeamChangeAttempts.For(space.TeamId, new TeamChangeSubject(space.AssignmentId, space.MemberId, _newcomerId, _projectViewerRoleId, NoSuchProjectId), change, canonical);

    private static void ShouldBeDenied(RoutingAnswer answer, bool canonical, string what)
    {
        answer.Status.ShouldBe(canonical ? HttpStatusCode.Forbidden : HttpStatusCode.OK, $"{what}: {answer.Raw}");
        answer.Code.ShouldBe(403, $"{what}: {answer.Raw}");
        answer.Body!["missingPermission"].ShouldNotBeNull($"{what}: the existing permission-denied shape names the missing permission: {answer.Raw}");
    }

    private async Task ShouldBeUnchangedAsync(OwnedSpace space)
    {
        var stored = await _fixture.Run<ITeamDataProvider, Team>(teams => teams.GetByIdAsync(space.TeamId));
        var members = await _fixture.Run<ITeamDataProvider, List<TeamMember>>(teams => teams.GetMembersByTeamIdAsync(space.TeamId));
        var assignments = await _fixture.Run<IScopedUserRoleDataProvider, List<ScopedUserRole>>(scopedRoles => scopedRoles.GetByTeamIdsAsync([space.TeamId]));

        stored.ShouldNotBeNull("the owners team must not be deleted");
        stored.Name.ShouldStartWith("Space Owners (");
        members.Select(m => m.UserId).ShouldNotContain(_newcomerId);
        members.Select(m => m.UserId).ShouldContain(space.MemberId);
        assignments.Max(a => a.Id).ShouldBe(space.AssignmentId, "no assignment may be added or removed");
        (await _fixture.Run<IScopedUserRoleDataProvider, List<int>>(scopedRoles => scopedRoles.GetProjectScopeAsync(space.AssignmentId))).ShouldBeEmpty();
    }

    // ── World ────────────────────────────────────────────────────────────────────────────────────

    // A space and its owners team, as SpaceService creates them, with an owner who is a member, a bystander member and a second assignment;
    // withSystemRole makes it the seeded default space, whose owners team is the administrators team holding System Administrator.
    private async Task<OwnedSpace> SeedOwnedSpaceAsync(bool withSystemRole)
    {
        var suffix = Guid.NewGuid().ToString("N");
        var ownerName = $"owner-{suffix}";
        var owner = await IdentityTestUsers.CreatePersonAsync(_fixture, ownerName);
        var ownerId = await IdentityTestUsers.UserIdAsync(_fixture, ownerName);
        var memberId = (await _fixture.CreateUserAsync($"member-{suffix}", IdentityTestUsers.Password)).UserAccount.Id;
        OwnedSpace seeded = null;

        await _fixture.Run<IRepository, IUnitOfWork, IUserRoleDataProvider>(async (repository, unitOfWork, roles) =>
        {
            var space = await InsertAsync(repository, unitOfWork, new Space { Name = $"s-{suffix[..12]}", Slug = $"s-{suffix[..12]}", Json = "{}", Description = string.Empty });
            var team = await InsertAsync(repository, unitOfWork, new Team { Name = $"Space Owners (s-{suffix[..12]})", SpaceId = 0, IsBuiltIn = true });

            await InsertAsync(repository, unitOfWork, new TeamMember { TeamId = team.Id, UserId = ownerId });
            await InsertAsync(repository, unitOfWork, new TeamMember { TeamId = team.Id, UserId = memberId });
            await InsertAsync(repository, unitOfWork, new ScopedUserRole { TeamId = team.Id, UserRoleId = (await roles.GetByNameAsync(BuiltInRoles.SpaceOwner.Name)).Id, SpaceId = space.Id });

            if (withSystemRole) await InsertAsync(repository, unitOfWork, new ScopedUserRole { TeamId = team.Id, UserRoleId = (await roles.GetByNameAsync(BuiltInRoles.SystemAdministrator.Name)).Id, SpaceId = null });

            var assignment = await InsertAsync(repository, unitOfWork, new ScopedUserRole { TeamId = team.Id, UserRoleId = _projectViewerRoleId, SpaceId = space.Id });

            space.OwnerTeamId = team.Id;
            await unitOfWork.SaveChangesAsync();

            seeded = new OwnedSpace(space.Id, team.Id, assignment.Id, memberId, owner);
        });

        return seeded;
    }

    // An owner of the space through an ordinary team of that space.
    private async Task<RoutingCaller> SpaceTeamOwnerAsync(int spaceId)
    {
        var name = $"space-team-owner-{Guid.NewGuid():N}";
        var caller = await IdentityTestUsers.CreatePersonAsync(_fixture, name);
        var userId = await IdentityTestUsers.UserIdAsync(_fixture, name);

        await _fixture.Run<IRepository, IUnitOfWork, IUserRoleDataProvider>(async (repository, unitOfWork, roles) =>
        {
            var team = await InsertAsync(repository, unitOfWork, new Team { Name = $"owners-{Guid.NewGuid():N}", SpaceId = spaceId });

            await InsertAsync(repository, unitOfWork, new TeamMember { TeamId = team.Id, UserId = userId });
            await InsertAsync(repository, unitOfWork, new ScopedUserRole { TeamId = team.Id, UserRoleId = (await roles.GetByNameAsync(BuiltInRoles.SpaceOwner.Name)).Id, SpaceId = spaceId });
        });

        return caller;
    }

    // A role that lets its holders do nothing to teams, assigned without a space: enough to make the team a system team.
    private async Task GrantSystemLevelRoleAsync(int teamId)
    {
        var roleId = await TaskViewerRoleAsync();

        await _fixture.Run<IRepository, IUnitOfWork>((repository, unitOfWork) => InsertAsync(repository, unitOfWork, new ScopedUserRole { TeamId = teamId, UserRoleId = roleId, SpaceId = null }));
    }

    // A role whose only permission applies at system level as well as in a space, so it may be assigned without a space.
    private Task<int> TaskViewerRoleAsync() => _fixture.Run<IUserRoleDataProvider, int>(async roles =>
    {
        var role = new UserRole { Name = $"task-viewer-{Guid.NewGuid():N}", IsBuiltIn = false };

        await roles.AddAsync(role);
        await roles.SetPermissionsAsync(role.Id, [nameof(Permission.TaskView)]);

        return role.Id;
    });

    private static async Task<T> InsertAsync<T>(IRepository repository, IUnitOfWork unitOfWork, T entity) where T : class, Squid.Core.Persistence.Entities.IEntity
    {
        await repository.InsertAsync(entity);
        await unitOfWork.SaveChangesAsync();

        return entity;
    }
}
