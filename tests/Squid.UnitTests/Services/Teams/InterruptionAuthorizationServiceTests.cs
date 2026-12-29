using System;
using System.Collections.Generic;
using System.Linq;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Authorization;
using Squid.Core.Services.DataSeeding;
using Squid.Core.Services.Authorization.Scopes;
using Squid.Core.Services.Deployments.Interruptions;
using Squid.Core.Services.Teams;
using Squid.Message.Enums;
using Squid.Message.Enums.Deployments;
using Squid.Message.Models.Authorization;
using Squid.UnitTests.Services.Authorization;

namespace Squid.UnitTests.Services.Teams;

/// <summary>
/// Decision matrix for who may act on (submit / take responsibility for) an interruption. The override
/// branch runs through the REAL <see cref="AuthorizationService"/> over mocked role/team data so the
/// matrix exercises the production space filter, AdministerSystem short-circuit and scope restrictions.
/// </summary>
public class InterruptionAuthorizationServiceTests
{
    private const int UserId = 42;
    private const int InterruptionSpaceId = 1;
    private const int ResponsibleTeamId = 10;
    private const int RoleTeamId = 20;
    private const int ProjectId = 3;
    private const int EnvironmentId = 4;
    private const int ProjectGroupId = 30;

    private readonly Mock<ITeamDataProvider> _teamDataProvider = new();
    private readonly Mock<IScopedUserRoleDataProvider> _scopedRoles = new();
    private readonly Mock<IUserRoleDataProvider> _roles = new();
    private readonly Mock<IResourceScopeResolver> _deployments = new();
    private readonly Mock<IResourceScopeResolverRegistry> _resolvers = new();
    private readonly InterruptionAuthorizationService _sut;

    public InterruptionAuthorizationServiceTests()
    {
        var authorizationService = new AuthorizationService(_teamDataProvider.Object, _scopedRoles.ServeRolesWithScopes().Object, _roles.Object, ProjectAccessMocks.Reader());

        _resolvers.Setup(r => r.Get(ResourceKind.Deployment)).Returns(_deployments.Object);
        _sut = new InterruptionAuthorizationService(_teamDataProvider.Object, authorizationService, _resolvers.Object);

        _deployments.Setup(d => d.ResolveAsync(It.Is<IReadOnlyCollection<int>>(ids => ids.Single() == 5), It.IsAny<CancellationToken>())).ReturnsAsync([new ResourceScopeTarget(ProjectId, ProjectGroupId, EnvironmentId)]);
        _deployments.Setup(d => d.ResolveAsync(It.Is<IReadOnlyCollection<int>>(ids => ids.Single() != 5), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        _scopedRoles.Setup(s => s.GetProjectScopeAsync(It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(new List<int>());
        _scopedRoles.Setup(s => s.GetEnvironmentScopeAsync(It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(new List<int>());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("abc,,")]
    [InlineData(",,,")]
    [InlineData("0,0")]
    public async Task NoEffectiveTeams_IsUnrestricted_WithoutAnyLookup(string responsibleTeamIds)
    {
        var access = await _sut.EnsureCanActAsync(Interruption(responsibleTeamIds), UserId);

        access.ShouldBe(InterruptionAccess.Unrestricted);
        _teamDataProvider.Verify(p => p.IsUserInAnyTeamAsync(It.IsAny<int>(), It.IsAny<List<int>>(), It.IsAny<CancellationToken>()), Times.Never);
        _teamDataProvider.Verify(p => p.GetTeamIdsByUserIdAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task TeamMember_ActsAsMember_WithoutConsultingRoles()
    {
        _teamDataProvider.Setup(p => p.IsUserInAnyTeamAsync(UserId, It.Is<List<int>>(ids => ids.Contains(1) && ids.Contains(2)), It.IsAny<CancellationToken>())).ReturnsAsync(true);

        var access = await _sut.EnsureCanActAsync(Interruption("1,2"), UserId);

        access.ShouldBe(InterruptionAccess.TeamMember);
        _teamDataProvider.Verify(p => p.GetTeamIdsByUserIdAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
        _deployments.Verify(d => d.ResolveAsync(It.IsAny<IReadOnlyCollection<int>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData("system-administrator", InterruptionAccess.AdministratorOverride)]
    [InlineData("space-owner-same-space", InterruptionAccess.AdministratorOverride)]
    [InlineData("space-owner-system-scoped", InterruptionAccess.AdministratorOverride)]
    [InlineData("space-owner-scoped-to-this-project", InterruptionAccess.AdministratorOverride)]
    [InlineData("space-owner-another-space", InterruptionAccess.Denied)]
    [InlineData("space-owner-scoped-to-another-project", InterruptionAccess.Denied)]
    [InlineData("space-owner-scoped-to-another-environment", InterruptionAccess.Denied)]
    [InlineData("space-owner-scoped-to-this-environment", InterruptionAccess.AdministratorOverride)]
    [InlineData("space-owner-scoped-to-this-project-group", InterruptionAccess.AdministratorOverride)]
    [InlineData("space-owner-scoped-to-another-project-group", InterruptionAccess.Denied)]
    [InlineData("project-deployer-same-space", InterruptionAccess.Denied)]
    [InlineData("no-roles", InterruptionAccess.Denied)]
    [InlineData("no-teams", InterruptionAccess.Denied)]
    public async Task NonMember_IsAllowedOnlyThroughTheOverridePermissionInTheInterruptionsSpace(string caller, InterruptionAccess expected)
    {
        ArrangeCaller(caller);

        var access = await _sut.GetAccessAsync(Interruption(ResponsibleTeamId.ToString()), UserId);

        access.ShouldBe(expected);
    }

    [Theory]
    [InlineData("space-owner-another-space")]
    [InlineData("project-deployer-same-space")]
    [InlineData("no-teams")]
    public async Task NonMemberWithoutOverride_EnsureCanAct_ThrowsNamingTheOverridePermission(string caller)
    {
        ArrangeCaller(caller);

        var ex = await Should.ThrowAsync<InvalidOperationException>(() => _sut.EnsureCanActAsync(Interruption(ResponsibleTeamId.ToString()), UserId));

        ex.Message.ShouldContain($"User {UserId} is not a member of any responsible team for this interruption");
        ex.Message.ShouldContain(nameof(Permission.InterruptionSubmitOverride));
    }

    [Fact]
    public async Task NonMemberSpaceOwner_EnsureCanAct_ReturnsAdministratorOverride()
    {
        ArrangeCaller("space-owner-same-space");

        var access = await _sut.EnsureCanActAsync(Interruption(ResponsibleTeamId.ToString()), UserId);

        access.ShouldBe(InterruptionAccess.AdministratorOverride);
    }

    [Theory]
    [InlineData("space-owner-scoped-to-this-project", InterruptionAccess.AdministratorOverride)]
    [InlineData("space-owner-scoped-to-another-project", InterruptionAccess.AdministratorOverride)]
    [InlineData("space-owner-scoped-to-another-project-group", InterruptionAccess.AdministratorOverride)]
    [InlineData("space-owner-another-space", InterruptionAccess.Denied)]
    public async Task OverrideCheck_WhenTheDeploymentIsGone_IsDecidedAtSpaceLevel(string caller, InterruptionAccess expected)
    {
        ArrangeCaller(caller);
        var interruption = Interruption(ResponsibleTeamId.ToString());
        interruption.DeploymentId = 404;

        (await _sut.GetAccessAsync(interruption, UserId)).ShouldBe(expected);
    }

    [Fact]
    public void OverridePermission_IsSpaceScopedAndGrantedToSpaceOwnerOnly()
    {
        Permission.InterruptionSubmitOverride.GetScope().ShouldBe(PermissionScope.SpaceOnly);
        BuiltInRoles.SpaceOwner.Permissions.ShouldContain(Permission.InterruptionSubmitOverride);
        BuiltInRoles.ProjectDeployer.Permissions.ShouldNotContain(Permission.InterruptionSubmitOverride);
        BuiltInRoles.All.Where(r => r.Permissions.Contains(Permission.InterruptionSubmitOverride)).Select(r => r.Name).ShouldBe([BuiltInRoles.SpaceOwner.Name]);
    }

    [Fact]
    public void OverridePermission_KeepsFixedOrdinals()
    {
        // Ordinals of pre-existing permissions must not move: the new value is appended at the end.
        ((int)Permission.AdministerSystem).ShouldBe(54);
        ((int)Permission.InterruptionSubmitOverride).ShouldBe(55);
        ((int)Permission.ProjectAccessEdit).ShouldBe(56);
        ((int)Permission.RunbookView).ShouldBe(57);
        ((int)Permission.RunbookEdit).ShouldBe(58);
        ((int)Permission.RunbookPublish).ShouldBe(59);
        ((int)Permission.RunbookRun).ShouldBe(60);
    }

    // ── Operator opt-out (Rule 8) ─────────────────────────────────────────────────────────────

    [Fact]
    public void AdministratorOverrideEnvVar_ConstantNamePinned()
    {
        // Strict-approval installations pin this name to switch the override off; renaming it would
        // silently re-enable administrator approvals for them.
        InterruptionAuthorizationService.AdministratorOverrideEnabledEnvVar.ShouldBe("SQUID_INTERRUPTION_ADMINISTRATOR_OVERRIDE_ENABLED");
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("", true)]
    [InlineData("   ", true)]
    [InlineData("true", true)]
    [InlineData("garbage", true)]
    [InlineData("false", false)]
    [InlineData(" FALSE ", false)]
    [InlineData("0", false)]
    [InlineData("no", false)]
    [InlineData("Off", false)]
    public void ParseAdministratorOverrideEnabled_DefaultsToEnabled_AndOnlyExplicitFalseyTokensDisable(string raw, bool expected)
    {
        InterruptionAuthorizationService.ParseAdministratorOverrideEnabled(raw).ShouldBe(expected);
    }

    [Theory]
    [InlineData("system-administrator")]
    [InlineData("space-owner-same-space")]
    public async Task OverrideDisabled_NonMembersAreDeniedEvenWithTheOverride_AndTeamMembersAreUnaffected(string caller)
    {
        ArrangeCaller(caller);
        var sut = new InterruptionAuthorizationService(_teamDataProvider.Object, new AuthorizationService(_teamDataProvider.Object, _scopedRoles.Object, _roles.Object, ProjectAccessMocks.Reader()), _resolvers.Object) { AdministratorOverrideEnabled = false };

        (await sut.GetAccessAsync(Interruption(ResponsibleTeamId.ToString()), UserId)).ShouldBe(InterruptionAccess.Denied);
        (await sut.GetAccessAsync(Interruption(null), UserId)).ShouldBe(InterruptionAccess.Unrestricted);
        _deployments.Verify(d => d.ResolveAsync(It.IsAny<IReadOnlyCollection<int>>(), It.IsAny<CancellationToken>()), Times.Never);

        _teamDataProvider.Setup(p => p.IsUserInAnyTeamAsync(UserId, It.IsAny<List<int>>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);

        (await sut.GetAccessAsync(Interruption(ResponsibleTeamId.ToString()), UserId)).ShouldBe(InterruptionAccess.TeamMember);
    }

    // ── Listing (one decision per pending interruption) ───────────────────────────────────────

    [Fact]
    public async Task GetAccessForEach_WithoutAResolvedUser_OffersOnlyTeamlessInterruptions_WithoutAnyLookup()
    {
        var access = await _sut.GetAccessForEachAsync([Interruption(null), Interruption("10"), Interruption("abc,,")], null);

        access.ShouldBe([InterruptionAccess.Unrestricted, InterruptionAccess.Denied, InterruptionAccess.Unrestricted]);
        _teamDataProvider.VerifyNoOtherCalls();
        _deployments.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData("system-administrator", InterruptionAccess.AdministratorOverride)]
    [InlineData("space-owner-same-space", InterruptionAccess.AdministratorOverride)]
    [InlineData("space-owner-another-space", InterruptionAccess.Denied)]
    [InlineData("no-teams", InterruptionAccess.Denied)]
    public async Task GetAccessForEach_AgreesWithTheSingleDecision_ForEveryInterruption(string caller, InterruptionAccess expectedForNonMemberTeam)
    {
        ArrangeCaller(caller);
        _teamDataProvider.Setup(p => p.IsUserInAnyTeamAsync(UserId, It.Is<List<int>>(ids => ids.Contains(RoleTeamId)), It.IsAny<CancellationToken>())).ReturnsAsync(caller != "no-teams");
        var interruptions = new List<DeploymentInterruption> { Interruption(ResponsibleTeamId.ToString()), Interruption(RoleTeamId.ToString()), Interruption(null), Interruption($"{ResponsibleTeamId},{RoleTeamId}") };

        var batch = await _sut.GetAccessForEachAsync(interruptions, UserId);

        batch[0].ShouldBe(expectedForNonMemberTeam);

        for (var i = 0; i < interruptions.Count; i++)
            batch[i].ShouldBe(await _sut.GetAccessAsync(interruptions[i], UserId), customMessage: $"listing and submit disagree for interruption #{i} ({interruptions[i].ResponsibleTeamIds})");
    }

    [Fact]
    public async Task GetAccessForEach_LoadsTheUsersTeamsOnce_AndChecksTheOverrideOncePerDeployment()
    {
        ArrangeCaller("space-owner-same-space");
        var authorization = new Mock<IAuthorizationService>();
        authorization.Setup(a => a.CheckPermissionAsync(It.IsAny<PermissionCheckRequest>(), It.IsAny<CancellationToken>())).ReturnsAsync(PermissionCheckResult.Authorized());
        var sut = new InterruptionAuthorizationService(_teamDataProvider.Object, authorization.Object, _resolvers.Object);
        var otherDeployment = Interruption("11");
        otherDeployment.DeploymentId = 6;

        var access = await sut.GetAccessForEachAsync([Interruption("10"), Interruption("12"), Interruption("13"), otherDeployment], UserId);

        access.ShouldAllBe(a => a == InterruptionAccess.AdministratorOverride);
        _teamDataProvider.Verify(p => p.GetTeamIdsByUserIdAsync(UserId, It.IsAny<CancellationToken>()), Times.Once);
        _teamDataProvider.Verify(p => p.IsUserInAnyTeamAsync(It.IsAny<int>(), It.IsAny<List<int>>(), It.IsAny<CancellationToken>()), Times.Never);
        authorization.Verify(a => a.CheckPermissionAsync(It.IsAny<PermissionCheckRequest>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
        _deployments.Verify(d => d.ResolveAsync(It.Is<IReadOnlyCollection<int>>(ids => ids.Single() == 5), It.IsAny<CancellationToken>()), Times.Once);
        _deployments.Verify(d => d.ResolveAsync(It.Is<IReadOnlyCollection<int>>(ids => ids.Single() == 6), It.IsAny<CancellationToken>()), Times.Once);
    }

    private void ArrangeCaller(string caller)
    {
        _teamDataProvider.Setup(p => p.IsUserInAnyTeamAsync(UserId, It.IsAny<List<int>>(), It.IsAny<CancellationToken>())).ReturnsAsync(false);
        _teamDataProvider.Setup(p => p.GetTeamIdsByUserIdAsync(UserId, It.IsAny<CancellationToken>())).ReturnsAsync(caller == "no-teams" ? new List<int>() : new List<int> { RoleTeamId });

        var (roleId, spaceId, permissions) = caller switch
        {
            "system-administrator" => (1, (int?)null, BuiltInRoles.SystemAdministrator.Permissions),
            "space-owner-same-space" or "space-owner-scoped-to-this-project" or "space-owner-scoped-to-another-project" or "space-owner-scoped-to-another-environment" or "space-owner-scoped-to-this-environment" or "space-owner-scoped-to-this-project-group" or "space-owner-scoped-to-another-project-group" => (2, InterruptionSpaceId, BuiltInRoles.SpaceOwner.Permissions),
            "space-owner-system-scoped" => (2, (int?)null, BuiltInRoles.SpaceOwner.Permissions),
            "space-owner-another-space" => (2, 2, BuiltInRoles.SpaceOwner.Permissions),
            "project-deployer-same-space" => (3, InterruptionSpaceId, BuiltInRoles.ProjectDeployer.Permissions),
            _ => (0, (int?)null, new List<Permission>())
        };

        var scopedRoles = roleId == 0 ? new List<ScopedUserRole>() : new List<ScopedUserRole> { new() { Id = 100, TeamId = RoleTeamId, UserRoleId = roleId, SpaceId = spaceId } };

        _scopedRoles.Setup(s => s.GetByTeamIdsAsync(It.IsAny<List<int>>(), It.IsAny<CancellationToken>())).ReturnsAsync(scopedRoles);
        _roles.Setup(r => r.GetPermissionsAsync(roleId, It.IsAny<CancellationToken>())).ReturnsAsync(permissions.Select(p => p.ToString()).ToList());

        if (caller == "space-owner-scoped-to-this-project")
            _scopedRoles.Setup(s => s.GetProjectScopeAsync(100, It.IsAny<CancellationToken>())).ReturnsAsync(new List<int> { ProjectId });

        if (caller == "space-owner-scoped-to-another-project")
            _scopedRoles.Setup(s => s.GetProjectScopeAsync(100, It.IsAny<CancellationToken>())).ReturnsAsync(new List<int> { 99 });

        if (caller == "space-owner-scoped-to-this-environment")
            _scopedRoles.Setup(s => s.GetEnvironmentScopeAsync(100, It.IsAny<CancellationToken>())).ReturnsAsync(new List<int> { EnvironmentId });

        if (caller == "space-owner-scoped-to-this-project-group")
            _scopedRoles.Setup(s => s.GetProjectGroupScopeAsync(100, It.IsAny<CancellationToken>())).ReturnsAsync(new List<int> { ProjectGroupId });

        if (caller == "space-owner-scoped-to-another-project-group")
            _scopedRoles.Setup(s => s.GetProjectGroupScopeAsync(100, It.IsAny<CancellationToken>())).ReturnsAsync(new List<int> { 99 });

        if (caller == "space-owner-scoped-to-another-environment")
            _scopedRoles.Setup(s => s.GetEnvironmentScopeAsync(100, It.IsAny<CancellationToken>())).ReturnsAsync(new List<int> { 99 });
    }

    private static DeploymentInterruption Interruption(string responsibleTeamIds)
        => new() { Id = 1, DeploymentId = 5, SpaceId = InterruptionSpaceId, ResponsibleTeamIds = responsibleTeamIds };
}
