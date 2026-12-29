using Squid.Core.Persistence;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DeploymentExecution;
using Squid.Core.Services.DeploymentExecution.Filtering;
using Squid.Message.Models.Machines;
using Squid.Message.Response;

namespace Squid.Core.Services.Machines;

public interface IMachineDataProvider : IScopedDependency
{
    Task AddMachineAsync(Machine machine, bool forceSave = true, CancellationToken cancellationToken = default);

    Task UpdateMachineAsync(Machine machine, bool forceSave = true, CancellationToken cancellationToken = default);

    /// <summary>
    /// Saves the health of a machine and nothing else of it. A check is no edit: it leaves no line in the machine's history, and what
    /// somebody changed while it ran stays.
    /// </summary>
    Task RecordHealthAsync(int machineId, MachineHealth health, CancellationToken cancellationToken = default);

    Task DeleteMachinesAsync(List<Machine> machines, bool forceSave = true, CancellationToken cancellationToken = default);

    /// <summary>
    /// P1-D.8 (Phase-8): legacy nullable-spaceId entry — kept for back-compat
    /// but new callers MUST use one of the explicit methods below. Calling
    /// with <paramref name="spaceId"/>=null is a cross-space scan that
    /// silently bypasses the space filter (the actual D.8 vulnerability:
    /// any MachineView holder without X-Space-Id header → enumerated every
    /// space's machines, endpoints, and thumbprints).
    /// </summary>
    [Obsolete("D.8: use GetMachinesInSpacePagingAsync(int spaceId, ...) for normal per-space listings, " +
              "or GetMachinesAllSpacesPagingAsync(...) when you EXPLICITLY need a cross-space scan " +
              "(e.g. AdministerSystem dashboards, recurring health-check sweep). Calling this " +
              "method with a null spaceId silently lists every space's machines — D.8 vector.")]
    Task<(int count, List<Machine>)> GetMachinePagingAsync(int? spaceId = null, int? pageIndex = null, int? pageSize = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists machines in ONE space. Caller MUST supply a non-null
    /// <paramref name="spaceId"/> — this is enforced at the type level
    /// (no nullable). Use this for any user-facing endpoint where the
    /// caller's permission is scoped to a single space.
    /// </summary>
    Task<(int count, List<Machine>)> GetMachinesInSpacePagingAsync(int spaceId, int? pageIndex = null, int? pageSize = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists machines across ALL spaces. Use ONLY when the caller has
    /// genuinely cross-space privilege (AdministerSystem) or the work is
    /// system-internal (recurring health-check sweep, retention policy
    /// enforcement, etc.). The explicit name forces every call site to
    /// be intentional — you can't accidentally cross-space-scan by
    /// passing null any more.
    /// </summary>
    Task<(int count, List<Machine>)> GetMachinesAllSpacesPagingAsync(int? pageIndex = null, int? pageSize = null, CancellationToken cancellationToken = default);

    /// <summary>One page of ONE space's machines, in list order (name, then id), with the space's total count.</summary>
    Task<PagedResult<Machine>> GetMachinesInSpacePageAsync(int spaceId, int skip, int take, CancellationToken cancellationToken = default);

    /// <summary>Every machine of ONE space in list order (name, then id), for a caller whose scope must be applied before paging.</summary>
    Task<List<Machine>> GetMachinesInSpaceInListOrderAsync(int spaceId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Every machine across ALL spaces, least recently health-checked first: never-checked machines, then by <c>HealthLastChecked</c>, then by id.
    /// System-internal (the health-check sweep): a machine the sweep had to defer keeps its old check time, so it is first in the next sweep.
    /// </summary>
    Task<List<Machine>> GetMachinesAllSpacesLeastRecentlyCheckedFirstAsync(CancellationToken cancellationToken = default);

    Task<Machine> GetMachinesByIdAsync(int id, CancellationToken cancellationToken);

    Task<List<Machine>> GetMachinesByIdsAsync(List<int> ids, CancellationToken cancellationToken);

    Task<List<Machine>> GetMachinesByFilterAsync(HashSet<int> environmentIds, HashSet<string> machineRoles, CancellationToken cancellationToken = default);

    Task<Machine?> GetMachineBySubscriptionIdAsync(string subscriptionId, CancellationToken cancellationToken = default);

    Task<bool> ExistsBySubscriptionIdAsync(string subscriptionId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<string>> GetPollingThumbprintsAsync(CancellationToken cancellationToken = default);

    Task<Machine?> GetMachineByEndpointUriAsync(string uri, CancellationToken cancellationToken = default);

    Task<List<Machine>> GetMachinesByPolicyIdAsync(int policyId, CancellationToken cancellationToken = default);

    Task<bool> ExistsByNameAsync(string name, int spaceId, CancellationToken cancellationToken = default);
}

public class MachineDataProvider(IUnitOfWork unitOfWork, IRepository repository) : IMachineDataProvider
{
    public async Task AddMachineAsync(Machine machine, bool forceSave = true, CancellationToken cancellationToken = default)
    {
        await repository.InsertAsync(machine, cancellationToken).ConfigureAwait(false);

        if (forceSave) await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task UpdateMachineAsync(Machine machine, bool forceSave = true, CancellationToken cancellationToken = default)
    {
        await repository.UpdateAsync(machine, cancellationToken).ConfigureAwait(false);

        if (forceSave) await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task RecordHealthAsync(int machineId, MachineHealth health, CancellationToken cancellationToken = default)
    {
        await repository.ExecuteUpdateAsync<Machine>(
            m => m.Id == machineId,
            s => s.SetProperty(m => m.HealthStatus, health.Status)
                  .SetProperty(m => m.HealthDetail, health.Detail)
                  .SetProperty(m => m.HealthLastChecked, (DateTimeOffset?)health.CheckedAt)
                  .SetProperty(m => m.UnavailableSince, health.UnavailableSince),
            cancellationToken).ConfigureAwait(false);
    }

    public async Task DeleteMachinesAsync(List<Machine> machines, bool forceSave = true, CancellationToken cancellationToken = default)
    {
        await repository.DeleteAllAsync(machines, cancellationToken).ConfigureAwait(false);

        if (forceSave) await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    [Obsolete("See interface comment — call GetMachinesInSpacePagingAsync or GetMachinesAllSpacesPagingAsync instead.")]
    public Task<(int count, List<Machine>)> GetMachinePagingAsync(int? spaceId = null, int? pageIndex = null, int? pageSize = null, CancellationToken cancellationToken = default)
        => spaceId.HasValue
            ? GetMachinesInSpacePagingAsync(spaceId.Value, pageIndex, pageSize, cancellationToken)
            : GetMachinesAllSpacesPagingAsync(pageIndex, pageSize, cancellationToken);

    public async Task<(int count, List<Machine>)> GetMachinesInSpacePagingAsync(int spaceId, int? pageIndex = null, int? pageSize = null, CancellationToken cancellationToken = default)
    {
        var query = InSpace(spaceId);
        return await PageAsync(query, pageIndex, pageSize, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PagedResult<Machine>> GetMachinesInSpacePageAsync(int spaceId, int skip, int take, CancellationToken cancellationToken = default)
    {
        var query = InSpace(spaceId);

        var totalCount = await query.CountAsync(cancellationToken).ConfigureAwait(false);
        var items = await InListOrder(query).Skip(skip).Take(take).ToListAsync(cancellationToken).ConfigureAwait(false);

        return new PagedResult<Machine> { Items = items, TotalCount = totalCount };
    }

    public async Task<List<Machine>> GetMachinesInSpaceInListOrderAsync(int spaceId, CancellationToken cancellationToken = default)
    {
        return await InListOrder(InSpace(spaceId)).ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    // The one space filter every per-space machine list shares; each list adds only its own ordering and paging.
    private IQueryable<Machine> InSpace(int spaceId) => repository.Query<Machine>().Where(m => m.SpaceId == spaceId);

    private static IQueryable<Machine> InListOrder(IQueryable<Machine> query) => query.OrderBy(m => m.Name).ThenBy(m => m.Id);

    public async Task<(int count, List<Machine>)> GetMachinesAllSpacesPagingAsync(int? pageIndex = null, int? pageSize = null, CancellationToken cancellationToken = default)
    {
        var query = repository.Query<Machine>();
        return await PageAsync(query, pageIndex, pageSize, cancellationToken).ConfigureAwait(false);
    }

    public async Task<List<Machine>> GetMachinesAllSpacesLeastRecentlyCheckedFirstAsync(CancellationToken cancellationToken = default)
    {
        return await repository.QueryNoTracking<Machine>().OrderBy(m => m.HealthLastChecked != null).ThenBy(m => m.HealthLastChecked).ThenBy(m => m.Id).ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<(int count, List<Machine>)> PageAsync(IQueryable<Machine> query, int? pageIndex, int? pageSize, CancellationToken cancellationToken)
    {
        var count = await query.CountAsync(cancellationToken).ConfigureAwait(false);

        if (pageIndex.HasValue && pageSize.HasValue)
            query = query.Skip((pageIndex.Value - 1) * pageSize.Value).Take(pageSize.Value);

        return (count, await query.ToListAsync(cancellationToken).ConfigureAwait(false));
    }

    public async Task<Machine> GetMachinesByIdAsync(int id, CancellationToken cancellationToken)
    {
        return await repository.Query<Machine>(x => id == x.Id).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<List<Machine>> GetMachinesByIdsAsync(List<int> ids, CancellationToken cancellationToken)
    {
        return await repository.Query<Machine>(x => ids.Contains(x.Id)).ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<List<Machine>> GetMachinesByFilterAsync(HashSet<int> environmentIds, HashSet<string> machineRoles, CancellationToken cancellationToken = default)
    {
        var machines = await repository.QueryNoTracking<Machine>(m => !m.IsDisabled).ToListAsync(cancellationToken).ConfigureAwait(false);

        if (environmentIds.Count > 0)
            machines = machines.Where(m => DeploymentTargetFinder.ParseIds(m.EnvironmentIds).Overlaps(environmentIds)).ToList();

        if (machineRoles.Count > 0)
            machines = machines.Where(m => DeploymentTargetFinder.ParseRoles(m.Roles).Overlaps(machineRoles)).ToList();

        return machines;
    }

    public async Task<Machine?> GetMachineBySubscriptionIdAsync(string subscriptionId, CancellationToken cancellationToken = default)
    {
        return await repository
            .Query<Machine>()
            .Where(m => PostgresFunctions.JsonValue(m.Endpoint, "SubscriptionId") == subscriptionId)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<bool> ExistsBySubscriptionIdAsync(string subscriptionId, CancellationToken cancellationToken = default)
    {
        return await repository
            .Query<Machine>()
            .Where(m => PostgresFunctions.JsonValue(m.Endpoint, "SubscriptionId") == subscriptionId)
            .AnyAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<bool> ExistsByNameAsync(string name, int spaceId, CancellationToken cancellationToken = default)
    {
        return await repository.Query<Machine>(m => m.Name == name && m.SpaceId == spaceId)
            .AnyAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<string>> GetPollingThumbprintsAsync(CancellationToken cancellationToken = default)
    {
        return await repository
            .Query<Machine>()
            .Where(m => !m.IsDisabled && PostgresFunctions.JsonValue(m.Endpoint, "SubscriptionId") != null)
            .Select(m => PostgresFunctions.JsonValue(m.Endpoint, "Thumbprint"))
            .Where(t => t != null)
            .Distinct()
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<Machine?> GetMachineByEndpointUriAsync(string uri, CancellationToken cancellationToken = default)
    {
        return await repository
            .Query<Machine>()
            .Where(m => PostgresFunctions.JsonValue(m.Endpoint, "Uri") == uri)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<List<Machine>> GetMachinesByPolicyIdAsync(int policyId, CancellationToken cancellationToken = default)
    {
        return await repository
            .Query<Machine>(m => m.MachinePolicyId == policyId)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
    }
}
