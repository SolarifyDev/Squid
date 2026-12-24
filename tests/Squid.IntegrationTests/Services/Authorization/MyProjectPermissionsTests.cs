using System.Linq;
using Mediator.Net;
using Squid.Core.Services.Authorization;
using Squid.Core.Services.Authorization.Exceptions;
using Squid.IntegrationTests.Services.Authorization.Frozen;
using Squid.Message.Enums;
using Squid.Message.Models.Authorization;
using Squid.Message.Models.Deployments.Project;
using Squid.Message.Requests.Deployments.Project;

namespace Squid.IntegrationTests.Services.Authorization;

/// <summary>What a caller is told they may do with a project, against what they are allowed: every caller of <see cref="FrozenWorld"/>, every permission, in each environment, with every setting.</summary>
public class MyProjectPermissionsTests : FrozenWorldTestBase<MyProjectPermissionsTests>
{
    private const int MadeLater = 299;

    // Those there are, and one that is made later.
    private static readonly int[] Environments = [FrozenWorld.Test, FrozenWorld.Production, MadeLater];

    public MyProjectPermissionsTests() : base("MyProjectPermissions", "squid_it_my_project_permissions")
    {
    }

    [Theory]
    [InlineData(ProjectAccess.FollowsSpace)]
    [InlineData(ProjectAccess.Private)]
    [InlineData(ProjectAccess.Open)]
    public async Task WhatACallerIsTold_IsWhatTheyAreAllowed(ProjectAccess access)
    {
        await SeedAsync();
        if (access != ProjectAccess.FollowsSpace) await RunSqlAsync(FrozenWorld.AccessSql(FrozenWorld.Shop, access));

        foreach (var caller in FrozenCallers.All.Where(caller => !caller.IsInternal && !caller.IsUnidentified))
        {
            var allowed = await AllowedAsync(caller, FrozenWorld.Shop, FrozenWorld.Front);
            var told = await AskAsync(caller, FrozenWorld.Shop);

            if (told == null)
            {
                allowed.Where(line => line.StartsWith($"{Permission.ProjectView} ")).ShouldBeEmpty(caller.Name);
                continue;
            }

            told.Permissions.Select(Line).ShouldBe(allowed, ignoreOrder: true, customMessage: caller.Name);
        }
    }

    [Fact]
    public async Task AMemberWithoutARole_IsToldTheySeeAnOpenProjectOnly()
    {
        await SeedAsync();
        await RunSqlAsync(FrozenWorld.AccessSql(FrozenWorld.Shop, ProjectAccess.Open));

        var member = await AskAsync(Named("In a team without a role"), FrozenWorld.Shop);
        member.Permissions.Select(p => p.Permission).ShouldBe(["ProjectView", "ReleaseView", "DeploymentView"], ignoreOrder: true);
        member.Permissions.ShouldAllBe(p => !p.ThroughRole && p.AllEnvironments);

        (await AskAsync(Named("Project Viewer on the space"), FrozenWorld.Shop)).Permissions.ShouldAllBe(p => p.ThroughRole);
    }

    [Fact]
    public async Task SquidItself_MayDoEverything()
    {
        await SeedAsync();

        (await AskAsync(Named("Squid itself"), FrozenWorld.Shop)).Permissions.Select(p => p.Permission).ShouldBe(Enum.GetNames<Permission>(), ignoreOrder: true);
    }

    private Task<List<string>> AllowedAsync(FrozenCaller caller, int project, int group) => Run<IAuthorizationService, List<string>>(async authorization =>
    {
        var allowed = new List<string>();

        foreach (var permission in Enum.GetValues<Permission>())
        {
            var where = new List<int>();

            foreach (var environment in Environments)
            {
                var check = new PermissionCheckRequest { UserId = FrozenWorld.UserIdOf(caller), Permission = permission, SpaceId = FrozenWorld.Main, ProjectId = project, ProjectGroupId = group, EnvironmentId = environment };

                if ((await authorization.CheckPermissionAsync(check)).IsAuthorized) where.Add(environment);
            }

            if (where.Count > 0) allowed.Add(Line(permission.ToString(), where));
        }

        return allowed;
    });

    private static string Line(MyProjectPermissionDto permission) => Line(permission.Permission, permission.AllEnvironments ? Environments : permission.EnvironmentIds);

    private static string Line(string permission, IReadOnlyCollection<int> environments) => $"{permission} {string.Join(",", environments.Order())}";

    private async Task<MyProjectPermissionsDto> AskAsync(FrozenCaller caller, int project)
    {
        await using var scope = ScopeOf(caller);

        try
        {
            return (await scope.Resolve<IMediator>().RequestAsync<GetMyProjectPermissionsRequest, GetMyProjectPermissionsResponse>(new GetMyProjectPermissionsRequest { SpaceId = FrozenWorld.Main, ProjectId = project })).Data;
        }
        catch (Exception ex) when (ex is PermissionDeniedException or PrivateProjectException or ResourceInUngrantedSpaceException)
        {
            return null;
        }
    }

    private static FrozenCaller Named(string name) => FrozenCallers.All.Single(caller => caller.Name == name);
}
