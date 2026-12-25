using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Authorization.Exceptions;
using Squid.Core.Services.Authorization.Scopes;
using Squid.Core.Services.DataSeeding;
using Squid.Core.Services.Identity;
using Squid.Message.Commands.Authorization;
using Squid.Message.Enums;
using Squid.Message.Hardening;
using Squid.Message.Models.Authorization;

namespace Squid.Core.Services.Authorization;

/// <summary>
/// Nobody gives more than they hold. Asked before every write that lets somebody hold a role, or more of one: the caller must hold each permission it hands out, in the same space and at least as
/// widely, or a <see cref="PermissionDeniedException"/> says which one they do not. Taking access away is never refused here. Squid's own work is not limited.
/// The enforcement mode an install may have set keeps how it gave roles before this rule existed; what could not be done before is always held to it.
/// </summary>
public interface IRoleGivingGuard : IScopedDependency
{
    /// <summary>The role is about to be given in the space (null: at system level), limited to <paramref name="scope"/>; null limits it to nothing in particular.</summary>
    Task EnsureMayGiveAsync(UserRole role, int? spaceId, IRoleScope scope, CancellationToken ct);

    /// <summary>The role is about to be given on one project, to a person or a team. Always enforced.</summary>
    Task EnsureMayGiveOnProjectAsync(UserRole role, int spaceId, IRoleScope scope, CancellationToken ct);

    /// <summary>Where each of the roles could be given on the project, by the same rule as <see cref="EnsureMayGiveOnProjectAsync"/>. Empty for whoever does not decide who gets into it in every environment.</summary>
    Task<List<GivableRole>> GetGivableOnProjectAsync(IReadOnlyList<UserRole> roles, int projectId, int spaceId, CancellationToken ct);

    /// <summary>The scope of one assignment of the team is about to change; only what it did not cover before is handed out.</summary>
    Task EnsureMayChangeScopeAsync(UpdateRoleScopeCommand command, CancellationToken ct);

    /// <summary>Somebody is about to join the team, and to hold every role it holds.</summary>
    Task EnsureMayAddMemberAsync(int teamId, CancellationToken ct);

    /// <summary>The permissions are about to be added to the role, for everybody who holds it.</summary>
    Task EnsureMayAddPermissionsAsync(int userRoleId, IReadOnlyCollection<Permission> added, CancellationToken ct);

    /// <summary>Who gets into the project is about to change, in every environment, and with <see cref="ProjectAccess.Open"/> every member of its space is about to see it. Always enforced.</summary>
    Task EnsureMayChangeAccessAsync(int projectId, int spaceId, ProjectAccess access, CancellationToken ct);

    /// <summary>The project is about to join the group, and to be reached by every role that is limited to that group.</summary>
    Task EnsureMayMoveProjectAsync(Project project, int projectGroupId, CancellationToken ct);
}

/// <summary>Where somebody may give a role, and what it allows: in every environment, or only in those listed, which may be none.</summary>
public sealed record GivableRole(UserRole Role, IReadOnlyCollection<Permission> Permissions, bool AllEnvironments, IReadOnlyList<int> EnvironmentIds);

public sealed class RoleGivingGuard(ICurrentUser currentUser, IAuthorizationService authorizationService, IScopedUserRoleDataProvider scopedUserRoleDataProvider, IUserRoleDataProvider userRoleDataProvider, IResourceScopeResolverRegistry resourceScopeResolvers, IProjectAccessReader projectAccess) : IRoleGivingGuard
{
    private const string NotHeldReason = "Nobody can give more than they hold themselves: the same permission, in the same space and for at least the same projects and environments.";

    /// <summary>What a change hands out: the permissions of a role, where it is held, less what <paramref name="Before"/> already covered.</summary>
    private sealed record Gift(ScopedUserRoleWithScope Role, IReadOnlyCollection<Permission> Permissions, RoleScopeGrant Before = null)
    {
        public int? SpaceId => Role.Role.SpaceId;
        public RoleScopeGrant Scope => Role.EffectiveScope;
        /// <summary>Every project (or group) and environment the scope lists; what it leaves open means all of it.</summary>
        public IReadOnlyList<ResourceScopeTarget> Targets { get; init; } = [];
        /// <summary>What the caller holds of each permission there.</summary>
        public IReadOnlyList<PermissionGrants> Held { get; init; } = [];
        public ProjectAccessLevels Access { get; init; }
    }

    public async Task EnsureMayGiveAsync(UserRole role, int? spaceId, IRoleScope scope, CancellationToken ct) => await EnsureHeldAsync(await GiftsOfRoleAsync(role, spaceId, scope, ct).ConfigureAwait(false), ct).ConfigureAwait(false);

    public async Task EnsureMayGiveOnProjectAsync(UserRole role, int spaceId, IRoleScope scope, CancellationToken ct) => await EnsureHeldAsync(await GiftsOfRoleAsync(role, spaceId, scope, ct).ConfigureAwait(false), EnforcementMode.Strict, ct).ConfigureAwait(false);

    public async Task<List<GivableRole>> GetGivableOnProjectAsync(IReadOnlyList<UserRole> roles, int projectId, int spaceId, CancellationToken ct)
    {
        var gifts = await GiftsOfAsync(roles.Select(role => Given(role, spaceId, Only(projectId))).ToList(), ct).ConfigureAwait(false);
        var weighed = await WeighAsync([DecidingAbout(projectId, spaceId, ProjectAccess.FollowsSpace), .. gifts.Select(InEffect)], ct).ConfigureAwait(false);

        if (weighed == null) return roles.Zip(gifts, (role, gift) => new GivableRole(role, gift.Permissions, true, [])).ToList();
        if (FirstNotHeld(weighed[0]) != null) return [];

        return roles.Select((role, i) => WhereGivable(role, gifts[i].Permissions, weighed[i + 1])).ToList();
    }

    // An environment that none of the caller's roles names is one where they hold what they hold everywhere, so only the named ones can add something.
    private static GivableRole WhereGivable(UserRole role, IReadOnlyCollection<Permission> permissions, Gift gift)
    {
        if (FirstNotHeld(gift) == null) return new GivableRole(role, permissions, true, []);

        var named = gift.Held.SelectMany(permission => permission.Grants).SelectMany(grant => grant.EnvironmentIds).Distinct().Order();
        var environmentIds = named.Where(id => FirstNotHeld(gift with { Targets = gift.Targets.Select(target => target with { EnvironmentId = id }).ToList() }) == null).ToList();

        return new GivableRole(role, permissions, false, environmentIds);
    }

    private Task<List<Gift>> GiftsOfRoleAsync(UserRole role, int? spaceId, IRoleScope scope, CancellationToken ct) => GiftsOfAsync([Given(role, spaceId, LimitedTo(RoleScopeGrant.Everything, scope))], ct);

    private static ScopedUserRoleWithScope Given(UserRole role, int? spaceId, RoleScopeGrant scope) => new(new ScopedUserRole { UserRoleId = role.Id, SpaceId = spaceId }, scope) { IsSpaceOwner = BuiltInRoles.IsSpaceOwner(role) };

    private static RoleScopeGrant Only(int projectId) => RoleScopeGrant.Everything with { ProjectIds = new HashSet<int> { projectId } };

    public async Task EnsureMayChangeScopeAsync(UpdateRoleScopeCommand command, CancellationToken ct)
    {
        var held = (await scopedUserRoleDataProvider.GetWithScopesByTeamAsync(command.TeamId, ct).ConfigureAwait(false)).Single(r => r.Role.Id == command.ScopedUserRoleId);
        var scope = LimitedTo(held.Scope, command);
        var gifts = await GiftsOfAsync([held with { Scope = scope }], ct).ConfigureAwait(false);

        await EnsureHeldAsync(gifts.Select(gift => gift with { Before = held.EffectiveScope }), ct).ConfigureAwait(false);
    }

    public async Task EnsureMayAddMemberAsync(int teamId, CancellationToken ct)
    {
        var held = await scopedUserRoleDataProvider.GetWithScopesByTeamAsync(teamId, ct).ConfigureAwait(false);

        await EnsureHeldAsync(await GiftsOfAsync(held, ct).ConfigureAwait(false), ct).ConfigureAwait(false);
    }

    public async Task EnsureMayAddPermissionsAsync(int userRoleId, IReadOnlyCollection<Permission> added, CancellationToken ct)
    {
        if (added.Count == 0) return;

        var assignments = await scopedUserRoleDataProvider.GetWithScopesByUserRoleAsync(userRoleId, ct).ConfigureAwait(false);

        await EnsureHeldAsync(assignments.Select(held => new Gift(held, added)), ct).ConfigureAwait(false);
    }

    public async Task EnsureMayChangeAccessAsync(int projectId, int spaceId, ProjectAccess access, CancellationToken ct) => await EnsureHeldAsync([DecidingAbout(projectId, spaceId, access)], EnforcementMode.Strict, ct).ConfigureAwait(false);

    private static Gift DecidingAbout(int projectId, int spaceId, ProjectAccess access)
    {
        IReadOnlyCollection<Permission> needed = access == ProjectAccess.Open ? [Permission.ProjectAccessEdit, .. AuthorizationService.OpenProjectPermissions] : [Permission.ProjectAccessEdit];

        return new Gift(new ScopedUserRoleWithScope(new ScopedUserRole { SpaceId = spaceId }, Only(projectId)), needed);
    }

    public async Task EnsureMayMoveProjectAsync(Project project, int projectGroupId, CancellationToken ct)
    {
        var held = (await scopedUserRoleDataProvider.GetWithScopesByProjectGroupAsync(projectGroupId, ct).ConfigureAwait(false)).Where(r => r.Role.SpaceId == null || r.Role.SpaceId == project.SpaceId).ToList();
        var gifts = await GiftsOfAsync(held.Select(r => r with { Scope = r.Scope with { ProjectIds = new HashSet<int> { project.Id } } }).ToList(), ct).ConfigureAwait(false);

        await EnsureHeldAsync(gifts.Zip(held, (gift, before) => gift with { Before = before.EffectiveScope }), ct).ConfigureAwait(false);
    }

    private static RoleScopeGrant LimitedTo(RoleScopeGrant grant, IRoleScope scope) => scope == null ? grant : grant with { ProjectIds = Ids(scope.ProjectIds), ProjectGroupIds = Ids(scope.ProjectGroupIds), EnvironmentIds = Ids(scope.EnvironmentIds) };

    private static HashSet<int> Ids(List<int> ids) => ids?.ToHashSet() ?? [];

    private async Task<List<Gift>> GiftsOfAsync(IReadOnlyList<ScopedUserRoleWithScope> roles, CancellationToken ct)
    {
        if (roles.Count == 0) return [];

        var permissions = await userRoleDataProvider.GetPermissionsAsync(roles.Select(r => r.Role.UserRoleId).ToHashSet(), ct).ConfigureAwait(false);

        return roles.Select(role => new Gift(role, permissions[role.Role.UserRoleId].Where(name => Enum.TryParse<Permission>(name, out _)).Select(Enum.Parse<Permission>).ToList())).ToList();
    }

    private Task EnsureHeldAsync(IEnumerable<Gift> handedOut, CancellationToken ct) => EnsureHeldAsync(handedOut, EnforcementModeReader.Read(UserRoleService.RoleAssignmentEnforcementEnvVar, EnforcementMode.Strict), ct);

    private async Task EnsureHeldAsync(IEnumerable<Gift> handedOut, EnforcementMode mode, CancellationToken ct)
    {
        var gifts = handedOut.Select(InEffect).Where(gift => gift.Permissions.Count > 0).ToList();

        if (mode == EnforcementMode.Off || gifts.Count == 0) return;

        foreach (var gift in await WeighAsync(gifts, ct).ConfigureAwait(false) ?? [])
        {
            if (FirstNotHeld(gift) is { } permission) Refuse(mode, gift, permission);
        }
    }

    // What the caller holds where each gift goes; null for whoever may give anything. Everything is read once for all the gifts, however many roles a team holds or teams hold a role.
    private async Task<List<Gift>> WeighAsync(List<Gift> gifts, CancellationToken ct)
    {
        if (currentUser.IsInternal) return null;

        var caller = await LoadCallerAsync(ct).ConfigureAwait(false);

        if (caller.Holds(null, [Permission.AdministerSystem])[0].IsGranted) return null;

        var groups = await GroupsOfAsync(gifts.SelectMany(gift => gift.Scope.ProjectIds).ToHashSet(), ct).ConfigureAwait(false);
        gifts = gifts.Select(gift => gift with { Held = caller.Holds(gift.SpaceId, gift.Permissions.ToList()), Targets = TargetsOf(gift.Scope, groups) }).ToList();
        var access = await AccessOfAsync(gifts, ct).ConfigureAwait(false);

        return gifts.Select(gift => gift with { Access = caller.HasPrivateProject(gift.SpaceId) ? MissingAsPrivate(access, gift, groups) : access }).ToList();
    }

    // A role held in a space grants nothing there with a permission that only works at system level.
    private static Gift InEffect(Gift gift) => gift with { Permissions = gift.Permissions.Where(p => gift.SpaceId == null || p.CanApplyAtSpaceLevel()).ToList() };

    // Somebody who is not known holds nothing.
    private async Task<CallerGrants> LoadCallerAsync(CancellationToken ct)
    {
        if (currentUser.Id is { } callerId) return await authorizationService.LoadRoleGrantsAsync(callerId, ct).ConfigureAwait(false);

        return new CallerGrants((_, permissions) => permissions.Select(p => PermissionGrants.Denied(p, "Nobody is signed in")).ToList(), _ => false);
    }

    private async Task<Dictionary<int, int?>> GroupsOfAsync(IReadOnlyCollection<int> projectIds, CancellationToken ct)
    {
        if (projectIds.Count == 0) return [];

        var located = await resourceScopeResolvers.Get(ResourceKind.Project).LocateAsync(projectIds, ct).ConfigureAwait(false);

        return located.ToDictionary(project => project.Id, project => project.Targets.Select(t => t.ProjectGroupId).FirstOrDefault());
    }

    private static List<ResourceScopeTarget> TargetsOf(RoleScopeGrant scope, Dictionary<int, int?> groups)
    {
        var listed = scope.ProjectIds.Select(id => new ResourceScopeTarget(id, groups.GetValueOrDefault(id))).Concat(scope.ProjectGroupIds.Select(id => new ResourceScopeTarget(ProjectGroupId: id)));
        var projects = ResourceScopeRules.IsProjectDimensionRestricted(scope) ? listed : [new ResourceScopeTarget()];
        var environments = ResourceScopeRules.IsEnvironmentRestricted(scope) ? scope.EnvironmentIds.Select(id => (int?)id).ToList() : [null];

        return projects.SelectMany(project => environments.Select(environmentId => project with { EnvironmentId = environmentId })).ToList();
    }

    // The scope before the change is asked about too: whether it reached a private project decides whether naming that project gives something new.
    private Task<ProjectAccessLevels> AccessOfAsync(List<Gift> gifts, CancellationToken ct)
    {
        var before = gifts.Where(gift => gift.Before != null).Select(gift => new PermissionGrants(gift.Held[0].Permission, [gift.Before]));

        return projectAccess.GetLevelsAsync([.. gifts.SelectMany(gift => gift.Held), .. before], gifts.SelectMany(gift => gift.Targets).ToList(), ct);
    }

    // Where a project is private, whoever it is hidden from is answered the same for the id of a project that does not exist. Elsewhere such an id is an ordinary one, as it always was.
    private static ProjectAccessLevels MissingAsPrivate(ProjectAccessLevels access, Gift gift, Dictionary<int, int?> found)
    {
        var missing = gift.Scope.ProjectIds.Where(id => !found.ContainsKey(id)).ToHashSet();

        return missing.Count == 0 ? access : access with { ByProjectId = access.ByProjectId.Where(p => !missing.Contains(p.Key)).Concat(missing.Select(id => KeyValuePair.Create(id, ProjectAccess.Private))).ToDictionary() };
    }

    private static Permission? FirstNotHeld(Gift gift)
    {
        var given = gift.Targets.Where(target => gift.Before == null || !ResourceScopeRules.AllowsAll(gift.Before, target, gift.Access)).ToList();

        return gift.Held.FirstOrDefault(permission => !given.All(target => permission.Grants.Any(held => IsAtLeast(held, gift, target))))?.Permission;
    }

    // Owning a space is more than holding each of its permissions: it reaches the private projects, now and later.
    private static bool IsAtLeast(RoleScopeGrant held, Gift gift, ResourceScopeTarget target) => (held.OwnsSpace || !gift.Scope.OwnsSpace) && ResourceScopeRules.AllowsAll(held, target, gift.Access);

    private void Refuse(EnforcementMode mode, Gift gift, Permission permission)
    {
        if (mode == EnforcementMode.Strict)
            throw new PermissionDeniedException(permission, NotHeldReason);

        Log.Warning("User {UserId} gives user role {UserRoleId} in space {SpaceId} without holding {Permission} there as widely; allowed because {EnvVar} is set to warn", currentUser.Id, gift.Role.Role.UserRoleId, gift.SpaceId, permission, UserRoleService.RoleAssignmentEnforcementEnvVar);
    }
}
