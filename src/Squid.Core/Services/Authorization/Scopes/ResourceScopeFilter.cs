using System.Linq.Expressions;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Authorization.Exceptions;
using Squid.Message.Models.Authorization;

namespace Squid.Core.Services.Authorization.Scopes;

public sealed class ResourceScopeFilter(IRepository repository, IProjectAccessReader projectAccess) : IResourceScopeContext, IResourceScopeFilter, IResourceScopeGuard
{
    private sealed class Frame(object message, ResourceScopeFrame scope)
    {
        public object Message { get; } = message;
        public ResourceScopeFrame Scope { get; } = scope;
        public IReadOnlyList<IReadOnlyList<RoleScopeGrant>> Visibility { get; set; }
    }

    private readonly Stack<Frame> _frames = new();

    public void Enter(object message, ResourceScopeFrame frame) => _frames.Push(new Frame(message, frame));

    // Pops the message's frame together with any frame a failed inner message left above it.
    public void Exit(object message)
    {
        if (!_frames.Any(frame => ReferenceEquals(frame.Message, message))) return;

        while (!ReferenceEquals(_frames.Pop().Message, message)) { }
    }

    public async Task EnsureAsync(IReadOnlyCollection<ResourceScopeTarget> targets, CancellationToken ct)
    {
        if (_frames.Count == 0 || targets.Count == 0) return;

        var grants = _frames.Peek().Scope.Grants;
        var access = await projectAccess.GetLevelsAsync(grants, targets, ct).ConfigureAwait(false);

        if (ResourceScopeRules.HiddenProjects(grants, targets, access).Count > 0)
            throw new PrivateProjectException();

        ResourceScopeRules.EnsureCovered(grants, targets, access, permission => $"Permission {permission} not granted to user for the resources this request acts on");
    }

    public Task EnsureAsync(int spaceId, IReadOnlyCollection<ResourceScopeTarget> targets, CancellationToken ct)
    {
        EnsureInAuthorizedSpace(spaceId);

        return EnsureAsync(targets, ct);
    }

    // A permission evaluated in one space says nothing about another; grants without a space hold everywhere, and a target of no space
    // (zero or less) is not limited, as before.
    private void EnsureInAuthorizedSpace(int spaceId)
    {
        if (_frames.Count == 0 || spaceId <= 0) return;

        var elsewhere = _frames.Peek().Scope.Grants.FirstOrDefault(permission => permission.SpaceId.HasValue && permission.SpaceId != spaceId);

        if (elsewhere != null)
            throw new ResourceInUngrantedSpaceException(spaceId, elsewhere.SpaceId);
    }

    public Task<IQueryable<T>> RestrictAsync<T>(IQueryable<T> query, CancellationToken ct) => Task.FromResult(Restrict(query));

    private IQueryable<T> Restrict<T>(IQueryable<T> query)
    {
        var columns = ResourceScopeColumnMap.ColumnsOf<T>();

        foreach (var grants in CurrentVisibility())
        {
            var predicate = ResourceScopePredicates.Build(grants, columns, World);

            if (predicate != null) query = query.Where(predicate);
        }

        return query;
    }

    public async Task<List<T>> FilterAsync<T>(IEnumerable<T> items, CancellationToken ct) where T : class, IEntity<int>
    {
        var all = items.ToList();

        if (all.Count == 0 || !await RestrictsAsync<T>(ct).ConfigureAwait(false)) return all;

        if (ResourceScopeColumnMap.PlacementsOf<T>() is { } placements) return all.Where(item => IsPlacedInScope(placements(item).ToList())).ToList();

        var ids = all.Select(item => item.Id).ToList();
        var visible = await Restrict(repository.QueryNoTracking<T>(item => ids.Contains(item.Id))).Select(item => item.Id).TagWith(ResourceScopeQueryTags.Visibility).ToListAsync(ct).ConfigureAwait(false);
        var visibleIds = visible.ToHashSet();

        return all.Where(item => visibleIds.Contains(item.Id)).ToList();
    }

    public Task<bool> RestrictsAsync<T>(CancellationToken ct) => Task.FromResult(CurrentVisibility().Any(Restricts<T>));

    private bool Restricts<T>(IReadOnlyList<RoleScopeGrant> grants) => ResourceScopeColumnMap.PlacementsOf<T>() == null ? ResourceScopePredicates.Build(grants, ResourceScopeColumnMap.ColumnsOf<T>(), World) != null : grants.All(grant => grant.OpenProjectsOnly || ResourceScopeRules.IsEnvironmentRestricted(grant));

    // An entity placed in several environments is visible when each of them is, to one role or another.
    private bool IsPlacedInScope(IReadOnlyList<ResourceScopeTarget> placements) => CurrentVisibility().All(grants => placements.All(target => grants.Any(grant => ResourceScopeRules.Allows(grant, target, ProjectAccessLevels.AllFollowSpace))));

    private ScopedProjects World => new(repository.QueryNoTracking<Project>(), repository.QueryNoTracking<ProjectAccessSetting>());

    private IReadOnlyList<IReadOnlyList<RoleScopeGrant>> CurrentVisibility()
    {
        if (_frames.Count == 0) return [];

        var frame = _frames.Peek();

        return frame.Visibility ??= frame.Scope.Grants.Select(permission => MergeByScope(permission.Grants)).ToList();
    }

    // Someone given a role on each of many projects holds as many grants; those that differ only in the projects they list read as one.
    private static IReadOnlyList<RoleScopeGrant> MergeByScope(IReadOnlyList<RoleScopeGrant> grants)
    {
        var listing = grants.Where(IsProjectList).ToList();

        if (listing.Count < 2) return grants;

        var merged = listing.GroupBy(grant => (grant.CoversPrivateProjects, string.Join(',', grant.EnvironmentIds.Order()))).Select(same => same.First() with { ProjectIds = same.SelectMany(g => g.ProjectIds).ToHashSet(), ProjectGroupIds = same.SelectMany(g => g.ProjectGroupIds).ToHashSet() });

        return grants.Where(grant => !IsProjectList(grant)).Concat(merged).ToList();
    }

    private static bool IsProjectList(RoleScopeGrant grant) => !grant.OpenProjectsOnly && ResourceScopeRules.IsProjectDimensionRestricted(grant);
}
