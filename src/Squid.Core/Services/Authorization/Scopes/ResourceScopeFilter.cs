using System.Linq.Expressions;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Authorization.Exceptions;
using Squid.Message.Models.Authorization;

namespace Squid.Core.Services.Authorization.Scopes;

public sealed class ResourceScopeFilter(IRepository repository) : IResourceScopeContext, IResourceScopeFilter, IResourceScopeGuard
{
    private sealed class Frame(object message, ResourceScopeFrame scope)
    {
        public object Message { get; } = message;
        public ResourceScopeFrame Scope { get; } = scope;
        public Task<IReadOnlyList<IReadOnlyList<RoleScopeGrant>>> Visibility { get; set; }
    }

    private readonly Stack<Frame> _frames = new();

    public void Enter(object message, ResourceScopeFrame frame) => _frames.Push(new Frame(message, frame));

    // Pops the message's frame together with any frame a failed inner message left above it.
    public void Exit(object message)
    {
        if (!_frames.Any(frame => ReferenceEquals(frame.Message, message))) return;

        while (!ReferenceEquals(_frames.Pop().Message, message)) { }
    }

    public void Ensure(IReadOnlyCollection<ResourceScopeTarget> targets)
    {
        if (_frames.Count == 0 || targets.Count == 0) return;

        var uncovered = _frames.Peek().Scope.Grants.FirstOrDefault(permission => !ResourceScopeRules.Covers(permission.Grants, targets));

        if (uncovered != null)
            throw new PermissionDeniedException(uncovered.Permission, $"Permission {uncovered.Permission} not granted to user for the resources this request acts on");
    }

    public void Ensure(int spaceId, IReadOnlyCollection<ResourceScopeTarget> targets)
    {
        EnsureInAuthorizedSpace(spaceId);

        Ensure(targets);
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

    public async Task<IQueryable<T>> RestrictAsync<T>(IQueryable<T> query, CancellationToken ct)
    {
        var columns = ResourceScopeColumnMap.ColumnsOf<T>();
        var visibility = await CurrentVisibilityAsync(ct).ConfigureAwait(false);

        foreach (var grants in visibility)
        {
            var predicate = ResourceScopePredicates.Build(grants, columns);

            if (predicate != null) query = query.Where(predicate);
        }

        return query;
    }

    public async Task<List<T>> FilterAsync<T>(IEnumerable<T> items, CancellationToken ct)
    {
        var visibility = await CurrentVisibilityAsync(ct).ConfigureAwait(false);
        var visible = items;

        foreach (var grants in visibility)
            visible = visible.Where(IsVisible<T>(grants)).ToList();

        return visible.ToList();
    }

    public async Task<bool> RestrictsAsync<T>(CancellationToken ct)
    {
        var visibility = await CurrentVisibilityAsync(ct).ConfigureAwait(false);

        return visibility.Any(grants => PredicateFor<T>(grants) != null);
    }

    private static Expression<Func<T, bool>> PredicateFor<T>(IReadOnlyList<RoleScopeGrant> grants) => ResourceScopeColumnMap.PlacementsOf<T>() == null ? ResourceScopePredicates.Build(grants, ResourceScopeColumnMap.ColumnsOf<T>()) : PlacementPredicate<T>(grants);

    private static Expression<Func<T, bool>> PlacementPredicate<T>(IReadOnlyList<RoleScopeGrant> grants)
    {
        var placements = ResourceScopeColumnMap.PlacementsOf<T>();
        var targetVisible = ResourceScopePredicates.Build(grants, ResourceScopeColumnMap.ColumnsOf<ResourceScopeTarget>())?.Compile();

        if (targetVisible == null) return null;

        return item => placements(item).All(targetVisible);
    }

    private static Func<T, bool> IsVisible<T>(IReadOnlyList<RoleScopeGrant> grants) => PredicateFor<T>(grants)?.Compile() ?? (_ => true);

    // The grants authorization loaded for the message; expanding group/project membership is the only extra read, and only when restricted.
    private Task<IReadOnlyList<IReadOnlyList<RoleScopeGrant>>> CurrentVisibilityAsync(CancellationToken ct)
    {
        if (_frames.Count == 0) return Task.FromResult<IReadOnlyList<IReadOnlyList<RoleScopeGrant>>>([]);

        var frame = _frames.Peek();

        return frame.Visibility ??= LoadVisibilityAsync(frame.Scope, ct);
    }

    private async Task<IReadOnlyList<IReadOnlyList<RoleScopeGrant>>> LoadVisibilityAsync(ResourceScopeFrame scope, CancellationToken ct)
    {
        var perPermission = new List<IReadOnlyList<RoleScopeGrant>>();

        foreach (var permission in scope.Grants)
            perPermission.Add(await ExpandForVisibilityAsync(permission.Grants, ct).ConfigureAwait(false));

        return perPermission;
    }

    // A role sees the projects of the groups it lists, and the groups of the projects it lists (to navigate to them).
    private async Task<IReadOnlyList<RoleScopeGrant>> ExpandForVisibilityAsync(IReadOnlyList<RoleScopeGrant> grants, CancellationToken ct)
    {
        var restricted = grants.Where(ResourceScopeRules.IsProjectDimensionRestricted).ToList();

        if (restricted.Count == 0) return grants;

        var placements = await LoadProjectPlacementsAsync(restricted, ct).ConfigureAwait(false);

        return grants.Select(grant => ResourceScopeRules.IsProjectDimensionRestricted(grant) ? Expand(grant, placements) : grant).ToList();
    }

    private async Task<List<(int ProjectId, int ProjectGroupId)>> LoadProjectPlacementsAsync(List<RoleScopeGrant> grants, CancellationToken ct)
    {
        var projectIds = grants.SelectMany(g => g.ProjectIds).Distinct().ToList();
        var groupIds = grants.SelectMany(g => g.ProjectGroupIds).Distinct().ToList();

        var rows = await repository.QueryNoTracking<Project>(p => projectIds.Contains(p.Id) || groupIds.Contains(p.ProjectGroupId)).Select(p => new { p.Id, p.ProjectGroupId }).TagWith(ResourceScopeQueryTags.Visibility).ToListAsync(ct).ConfigureAwait(false);

        return rows.Select(r => (r.Id, r.ProjectGroupId)).ToList();
    }

    private static RoleScopeGrant Expand(RoleScopeGrant grant, List<(int ProjectId, int ProjectGroupId)> placements)
    {
        var projectIds = grant.ProjectIds.Concat(placements.Where(p => grant.ProjectGroupIds.Contains(p.ProjectGroupId)).Select(p => p.ProjectId)).ToHashSet();
        var groupIds = grant.ProjectGroupIds.Concat(placements.Where(p => grant.ProjectIds.Contains(p.ProjectId)).Select(p => p.ProjectGroupId)).ToHashSet();

        return grant with { ProjectIds = projectIds, ProjectGroupIds = groupIds };
    }
}
