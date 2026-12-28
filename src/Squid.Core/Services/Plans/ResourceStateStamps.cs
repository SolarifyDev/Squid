using System.Globalization;
using System.Linq.Expressions;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Persistence.Entities.Apps;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Message.Enums;
using EnvironmentEntity = Squid.Core.Persistence.Entities.Deployments.Environment;

namespace Squid.Core.Services.Plans;

/// <inheritdoc cref="IResourceStateStamps"/>
public sealed class ResourceStateStamps(IRepository repository) : IResourceStateStamps
{
    private sealed record StampRow(int Id, string Stamp);

    private delegate Task<List<StampRow>> StampQuery(ResourceStateStamps self, int[] ids, CancellationToken ct);

    private static readonly IReadOnlyDictionary<ResourceKind, StampQuery> Queries = new Dictionary<ResourceKind, StampQuery>
    {
        [ResourceKind.Project] = (s, ids, ct) => s.ModifiedAsync<Project>(ids, ct),
        [ResourceKind.ProjectGroup] = (s, ids, ct) => s.ModifiedAsync<ProjectGroup>(ids, ct),
        [ResourceKind.Environment] = (s, ids, ct) => s.ModifiedAsync<EnvironmentEntity>(ids, ct),
        [ResourceKind.Release] = (s, ids, ct) => s.ModifiedAsync<Release>(ids, ct),
        [ResourceKind.Deployment] = (s, ids, ct) => s.ModifiedAsync<Deployment>(ids, ct),
        [ResourceKind.DeploymentProcess] = (s, ids, ct) => s.SelectAsync<DeploymentProcess>(ids, e => new StampRow(e.Id, "v" + e.Version), ct),
        [ResourceKind.DeploymentStep] = (s, ids, ct) => s.ModifiedAsync<DeploymentStep>(ids, ct),
        [ResourceKind.Channel] = (s, ids, ct) => s.ModifiedAsync<Channel>(ids, ct),
        [ResourceKind.ServerTask] = (s, ids, ct) => s.ServerTasksAsync(ids, ct),
        [ResourceKind.VariableSet] = (s, ids, ct) => s.VariableSetsAsync(ids, ct),
        [ResourceKind.Machine] = (s, ids, ct) => s.ModifiedAsync<Machine>(ids, ct),
        [ResourceKind.Interruption] = (s, ids, ct) => s.ModifiedAsync<DeploymentInterruption>(ids, ct),
        [ResourceKind.Lifecycle] = (s, ids, ct) => s.ModifiedAsync<Lifecycle>(ids, ct),
        [ResourceKind.DeploymentAccount] = (s, ids, ct) => s.ModifiedAsync<DeploymentAccount>(ids, ct),
        [ResourceKind.Certificate] = (s, ids, ct) => s.SelectAsync<Certificate>(ids, e => new StampRow(e.Id, "v" + e.Version), ct),
        [ResourceKind.ExternalFeed] = (s, ids, ct) => s.ModifiedAsync<ExternalFeed>(ids, ct),
        [ResourceKind.MachinePolicy] = (s, ids, ct) => s.ModifiedAsync<MachinePolicy>(ids, ct),
        [ResourceKind.TargetTag] = (s, ids, ct) => s.SelectAsync<TargetTag>(ids, e => new StampRow(e.Id, "name:" + e.Name), ct),
        [ResourceKind.Team] = (s, ids, ct) => s.ModifiedAsync<Team>(ids, ct),
        [ResourceKind.ScopedUserRole] = (s, ids, ct) => s.ModifiedAsync<ScopedUserRole>(ids, ct),
        [ResourceKind.LibraryVariableSet] = (s, ids, ct) => s.SelectAsync<LibraryVariableSet>(ids, e => new StampRow(e.Id, "v" + e.Version), ct),
        [ResourceKind.DeploymentAction] = (s, ids, ct) => s.ModifiedAsync<DeploymentAction>(ids, ct),
        [ResourceKind.RunbookRun] = (s, ids, ct) => s.ModifiedAsync<RunbookRun>(ids, ct),
        [ResourceKind.Runbook] = (s, ids, ct) => s.ModifiedAsync<Runbook>(ids, ct),
        [ResourceKind.AppSetup] = (s, ids, ct) => s.SelectAsync<AppSetupRun>(ids, e => new StampRow(e.Id, "v" + e.Claim + e.Status), ct)
    };

    public IReadOnlyCollection<ResourceKind> Kinds => (IReadOnlyCollection<ResourceKind>)Queries.Keys;

    public async Task<IReadOnlyDictionary<int, string>> StampAsync(ResourceKind kind, IReadOnlyCollection<int> ids, CancellationToken ct)
    {
        if (!Queries.TryGetValue(kind, out var query))
            throw new InvalidOperationException($"No state stamp is defined for {kind}");

        var distinct = ids.Distinct().ToArray();
        var rows = distinct.Length == 0 ? [] : await query(this, distinct, ct).ConfigureAwait(false);
        var found = rows.ToDictionary(r => r.Id, r => r.Stamp);

        return distinct.ToDictionary(id => id, id => found.GetValueOrDefault(id, IResourceStateStamps.Absent));
    }

    private async Task<List<StampRow>> ModifiedAsync<T>(int[] ids, CancellationToken ct) where T : class, IEntity<int>, IAuditable
    {
        var rows = await repository.QueryNoTracking<T>(e => ids.Contains(e.Id)).Select(e => new { e.Id, e.LastModifiedDate }).ToListAsync(ct).ConfigureAwait(false);

        return rows.Select(r => new StampRow(r.Id, Timestamp(r.LastModifiedDate))).ToList();
    }

    private Task<List<StampRow>> SelectAsync<T>(int[] ids, Expression<Func<T, StampRow>> select, CancellationToken ct) where T : class, IEntity<int> => repository.QueryNoTracking<T>(e => ids.Contains(e.Id)).Select(select).ToListAsync(ct);

    private Task<List<StampRow>> VariableSetsAsync(int[] ids, CancellationToken ct) =>
        repository.QueryNoTracking<VariableSet>(e => ids.Contains(e.Id) && e.OwnerType != VariableSetOwnerType.Runbook)
            .Select(e => new StampRow(e.Id, "v" + e.Version))
            .ToListAsync(ct);

    private async Task<List<StampRow>> ServerTasksAsync(int[] ids, CancellationToken ct)
    {
        var rows = await repository.QueryNoTracking<ServerTask>(e => ids.Contains(e.Id)).Select(e => new { e.Id, e.DataVersion, e.LastModifiedDate }).ToListAsync(ct).ConfigureAwait(false);

        return rows.Select(r => new StampRow(r.Id, r.DataVersion is { Length: > 0 } version ? "dv:" + Convert.ToHexString(version) : Timestamp(r.LastModifiedDate))).ToList();
    }

    private static string Timestamp(DateTimeOffset value) => value.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.ffffff'Z'", CultureInfo.InvariantCulture);
}
