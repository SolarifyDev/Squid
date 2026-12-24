using System.Linq;
using Mediator.Net;
using Squid.Core.Services.Authorization;
using Squid.Core.Services.Authorization.Exceptions;
using Squid.Core.Services.Authorization.Scopes;
using Squid.IntegrationTests.Helpers;
using Squid.IntegrationTests.Services.Authorization.Frozen;
using Squid.Message.Commands.Deployments.Project;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Project;
using Squid.Message.Requests.Deployments.Project;

namespace Squid.IntegrationTests.Services.Authorization;

/// <summary>The roles a caller is told they may give on a project, against giving each of them: every caller of <see cref="FrozenWorld"/>, every role, in all environments and in each one.</summary>
public class AvailableProjectRolesTests : FrozenWorldTestBase<AvailableProjectRolesTests>
{
    private const int Somebody = 299001;
    private const string DecidesInPart = "In a team without a role";
    private const string InBoth = "Deploys and edits steps";
    private const string SeesReleases = "Sees releases";
    private const string AllowsNothing = "Allows nothing";
    private const string FromAnotherVersion = "Has a permission of another version";

    private static readonly int[] Environments = [FrozenWorld.Test, FrozenWorld.Production];

    public AvailableProjectRolesTests() : base("AvailableProjectRoles", "squid_it_available_project_roles")
    {
    }

    [Theory]
    [InlineData(ProjectAccess.FollowsSpace)]
    [InlineData(ProjectAccess.Private)]
    [InlineData(ProjectAccess.Open)]
    public async Task WhatACallerIsTold_IsWhatTheyMayGive(ProjectAccess access)
    {
        await SeedWithMoreRolesAsync();
        if (access != ProjectAccess.FollowsSpace) await RunSqlAsync(FrozenWorld.AccessSql(FrozenWorld.Shop, access));

        var roles = await Run<IUserRoleDataProvider, List<(int Id, string Name)>>(async provider => (await provider.GetAllAsync()).Select(role => (role.Id, role.Name)).ToList());
        var givers = 0;

        foreach (var caller in FrozenCallers.All.Where(caller => !caller.IsUnidentified))
        {
            var given = new List<string>();

            foreach (var role in roles)
            {
                if (await MayGiveAsync(caller, role.Id, null)) given.Add($"{role.Name} everywhere");
                foreach (var environment in Environments) if (await MayGiveAsync(caller, role.Id, environment)) given.Add($"{role.Name} in {environment}");
            }

            (await AskAsync(caller) ?? []).SelectMany(Lines).ShouldBe(given, ignoreOrder: true, customMessage: caller.Name);
            if (given.Count > 0) givers++;
        }

        givers.ShouldBeGreaterThan(3, "otherwise nothing was compared");
    }

    [Fact]
    public async Task ARole_IsAvailableOnlyWhereEachOfItsPermissionsIsHeld()
    {
        await SeedWithMoreRolesAsync();

        var roles = (await AskAsync(Named(DecidesInPart))).ToDictionary(role => role.Name);

        roles["Project Publisher"].ShouldSatisfyAllConditions(r => r.AllEnvironments.ShouldBeFalse(), r => r.EnvironmentIds.ShouldBe([FrozenWorld.Test]), r => r.IsBuiltIn.ShouldBeTrue(), r => r.Permissions.ShouldContain("DeploymentCreate"));
        roles["Project Viewer"].EnvironmentIds.ShouldBe([FrozenWorld.Test, FrozenWorld.Production], ignoreOrder: true);
        roles["Decides"].AllEnvironments.ShouldBeTrue();
        roles.ShouldNotContainKey(InBoth, "one of its permissions is held in one environment only, the other in another");
        roles.Values.Select(role => role.UserRoleId).ShouldBeInOrder();
    }

    // Being a member shows an open project in every environment. That is no role, so it makes none givable.
    [Fact]
    public async Task WhatMembershipOfAnOpenProjectAdds_MakesNoRoleGivable()
    {
        await SeedWithMoreRolesAsync();
        await RunSqlAsync($"DELETE FROM scoped_user_role_environment WHERE scoped_user_role_id = 299003 AND environment_id = {FrozenWorld.Production}; INSERT INTO scoped_user_role_environment (scoped_user_role_id, environment_id) VALUES (299003, {FrozenWorld.Test});");
        var before = (await AskAsync(Named(DecidesInPart))).SelectMany(Lines).ToList();

        await RunSqlAsync(FrozenWorld.AccessSql(FrozenWorld.Shop, ProjectAccess.Open));

        await using (var scope = ScopeOf(Named(DecidesInPart)))
            (await scope.Resolve<IMyProjectPermissionsService>().GetAsync(FrozenWorld.Shop, default)).AsMember.ShouldContain(nameof(Permission.ReleaseView), "otherwise membership adds nothing here");

        var open = await AskAsync(Named(DecidesInPart));
        open.SelectMany(Lines).ShouldBe(before);
        open.Single(role => role.Name == SeesReleases).ShouldSatisfyAllConditions(r => r.AllEnvironments.ShouldBeFalse(), r => r.EnvironmentIds.ShouldBe([FrozenWorld.Test]));
    }

    [Fact]
    public async Task AnEnvironmentThatIsGoneOrOfAnotherSpace_IsNotOffered()
    {
        await SeedWithMoreRolesAsync();
        await RunSqlAsync($"INSERT INTO scoped_user_role_environment (scoped_user_role_id, environment_id) SELECT id, unnest(ARRAY[987654, {FrozenWorld.OtherEnvironment}]) FROM scoped_user_role WHERE id BETWEEN 299002 AND 299004; DELETE FROM scoped_user_role_environment WHERE scoped_user_role_id IN (299002, 299004) AND environment_id NOT IN (987654, {FrozenWorld.OtherEnvironment});");

        var roles = (await AskAsync(Named(DecidesInPart))).ToDictionary(role => role.Name);

        roles["Project Viewer"].EnvironmentIds.ShouldBe([FrozenWorld.Production]);
        roles.ShouldNotContainKey("Edits steps", "it could be given in those environments alone");
    }

    [Fact]
    public async Task HowMuchIsRead_DoesNotGrowWithTheRoles()
    {
        await SeedWithMoreRolesAsync();
        var few = new SqlCapture();
        var many = new SqlCapture();

        var before = await AskAsync(Named(DecidesInPart), few);
        await RunSqlAsync("INSERT INTO user_role (name, is_built_in) SELECT 'More ' || n, false FROM generate_series(1, 50) n; INSERT INTO user_role_permission (user_role_id, permission) SELECT id, 'DeploymentCreate' FROM user_role WHERE name LIKE 'More %';");
        var after = await AskAsync(Named(DecidesInPart), many);

        after.Count.ShouldBe(before.Count + 50);
        few.Commands.Count.ShouldBeGreaterThan(3);
        many.Commands.ShouldBe(few.Commands);
    }

    [Fact]
    public async Task WhoDecidesForSomeEnvironmentsOnly_MayGiveNothing_HoweverMuchElseTheyHoldEverywhere()
    {
        await SeedWithMoreRolesAsync();
        await RunSqlAsync($"""
            DELETE FROM scoped_user_role_environment WHERE scoped_user_role_id = 299003;
            INSERT INTO scoped_user_role_environment (scoped_user_role_id, environment_id) VALUES (299001, {FrozenWorld.Test});
            """);

        var caller = Named(DecidesInPart);
        var viewer = await Run<IUserRoleDataProvider, int>(async provider => (await provider.GetAllAsync()).Single(role => role.Name == "Project Viewer").Id);

        (await AskAsync(caller)).ShouldBeEmpty();
        (await MayGiveAsync(caller, viewer, null)).ShouldBeFalse();
        (await MayGiveAsync(caller, viewer, FrozenWorld.Test)).ShouldBeFalse();
    }

    // Beside the built-in roles: ones that allow nothing or something this version does not know, and a caller who holds everything about access but the rest in one environment each.
    private async Task SeedWithMoreRolesAsync()
    {
        await SeedAsync();

        var team = FrozenWorld.UserIdOf(Named(DecidesInPart)) * 10;

        await RunSqlAsync($"""
            INSERT INTO user_account (id, user_name, normalized_user_name, display_name, password_hash, is_disabled, is_system, is_service, created_date, last_modified_date) VALUES ({Somebody}, 'somebody', 'SOMEBODY', 'Somebody', '-', false, false, false, now(), now());
            INSERT INTO user_role (name, is_built_in) VALUES ('{AllowsNothing}', false), ('{FromAnotherVersion}', false), ('{InBoth}', false), ('Decides', false), ('Edits steps', false), ('{SeesReleases}', false);
            INSERT INTO user_role_permission (user_role_id, permission) SELECT id, 'NotKnownHere' FROM user_role WHERE name = '{FromAnotherVersion}';
            INSERT INTO user_role_permission (user_role_id, permission) SELECT id, unnest(ARRAY['DeploymentCreate', 'ProcessEdit']) FROM user_role WHERE name = '{InBoth}';
            INSERT INTO user_role_permission (user_role_id, permission) SELECT id, unnest(ARRAY['ProjectView', 'ProjectAccessEdit']) FROM user_role WHERE name = 'Decides';
            INSERT INTO user_role_permission (user_role_id, permission) SELECT id, 'ProcessEdit' FROM user_role WHERE name = 'Edits steps';
            INSERT INTO user_role_permission (user_role_id, permission) SELECT id, unnest(ARRAY['ProjectView', 'ReleaseView']) FROM user_role WHERE name = '{SeesReleases}';
            INSERT INTO scoped_user_role (id, team_id, user_role_id, space_id) SELECT 299001, {team}, id, {FrozenWorld.Main} FROM user_role WHERE name = 'Decides';
            INSERT INTO scoped_user_role (id, team_id, user_role_id, space_id) SELECT 299002, {team}, id, {FrozenWorld.Main} FROM user_role WHERE name = 'Project Deployer';
            INSERT INTO scoped_user_role (id, team_id, user_role_id, space_id) SELECT 299003, {team}, id, {FrozenWorld.Main} FROM user_role WHERE name = 'Project Viewer';
            INSERT INTO scoped_user_role (id, team_id, user_role_id, space_id) SELECT 299004, {team}, id, {FrozenWorld.Main} FROM user_role WHERE name = 'Edits steps';
            INSERT INTO scoped_user_role_project (scoped_user_role_id, project_id) SELECT id, {FrozenWorld.Shop} FROM scoped_user_role WHERE id BETWEEN 299001 AND 299004;
            INSERT INTO scoped_user_role_environment (scoped_user_role_id, environment_id) VALUES (299002, {FrozenWorld.Test}), (299003, {FrozenWorld.Production}), (299004, {FrozenWorld.Production});
            """);
    }

    // Giving it the way the page does, and taking it away behind everybody's back.
    private async Task<bool> MayGiveAsync(FrozenCaller caller, int userRoleId, int? environmentId)
    {
        await using var scope = ScopeOf(caller);

        try
        {
            await scope.Resolve<IMediator>().SendAsync<AddProjectRolesCommand, AddProjectRolesResponse>(new AddProjectRolesCommand { SpaceId = FrozenWorld.Main, ProjectId = FrozenWorld.Shop, UserIds = [Somebody], UserRoleId = userRoleId, AllEnvironments = environmentId == null, EnvironmentIds = environmentId is { } id ? [id] : [] });
        }
        catch (Exception ex) when (IsRefusal(ex) || ex is RoleNotForProjectsException)
        {
            return false;
        }

        await RunSqlAsync($"DELETE FROM scoped_user_role WHERE user_id = {Somebody};");

        return true;
    }

    private async Task<List<AvailableProjectRoleDto>> AskAsync(FrozenCaller caller, SqlCapture queries = null)
    {
        await using var asked = ScopeOf(caller);
        await using var scope = asked.BeginLifetimeScope(queries == null ? _ => { } : queries.Registration(ConnectionString));

        try
        {
            return (await scope.Resolve<IMediator>().RequestAsync<GetAvailableProjectRolesRequest, GetAvailableProjectRolesResponse>(new GetAvailableProjectRolesRequest { SpaceId = FrozenWorld.Main, ProjectId = FrozenWorld.Shop })).Data.Roles;
        }
        catch (Exception ex) when (IsRefusal(ex))
        {
            return null;
        }
    }

    private static bool IsRefusal(Exception ex) => ex is PermissionDeniedException or PrivateProjectException or ResourceInUngrantedSpaceException;

    private static IEnumerable<string> Lines(AvailableProjectRoleDto role) => (role.AllEnvironments ? [$"{role.Name} everywhere"] : Array.Empty<string>()).Concat((role.AllEnvironments ? Environments : [.. role.EnvironmentIds]).Select(environment => $"{role.Name} in {environment}"));

    private static FrozenCaller Named(string name) => FrozenCallers.All.Single(caller => caller.Name == name);
}
