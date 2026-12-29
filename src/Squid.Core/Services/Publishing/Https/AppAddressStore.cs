using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Apps;
using Squid.Message.Models.Apps;
using ProjectEntity = Squid.Core.Persistence.Entities.Deployments.Project;

namespace Squid.Core.Services.Publishing.Https;

public interface IAppAddressStore : IScopedDependency
{
    Task<AppAddress> FindAsync(int projectId, int environmentId, CancellationToken ct);

    /// <summary>The names on a server, each with the package its app is known by.</summary>
    Task<List<(AppAddress Address, string PackageId)>> FindOnServerAsync(int machineId, CancellationToken ct);

    /// <summary>Gives the app the first of the names nobody has. It has only one: any other goes.</summary>
    Task<AppAddress> GiveAsync(AppAddress wanted, IReadOnlyList<string> hosts, CancellationToken ct);

    Task RecordAsync(int machineId, string host, HttpsAppState state, CancellationToken ct);

    Task DropAsync(int projectId, int environmentId, CancellationToken ct);

    /// <summary>Takes the names on a server away that are not under the domain; without a domain, all of them.</summary>
    Task DropOnServerAsync(int machineId, string exceptUnder, CancellationToken ct);
}

public sealed class AppAddressStore(IRepository repository) : IAppAddressStore
{
    public Task<AppAddress> FindAsync(int projectId, int environmentId, CancellationToken ct) => repository.QueryNoTracking<AppAddress>(a => a.ProjectId == projectId && a.EnvironmentId == environmentId).FirstOrDefaultAsync(ct);

    public async Task<List<(AppAddress Address, string PackageId)>> FindOnServerAsync(int machineId, CancellationToken ct)
    {
        var found = from a in repository.QueryNoTracking<AppAddress>(a => a.MachineId == machineId)
                    join p in repository.QueryNoTracking<ProjectEntity>() on a.ProjectId equals p.Id
                    orderby a.Id
                    select new { Address = a, p.Json };

        return (await found.ToListAsync(ct).ConfigureAwait(false)).Select(f => (f.Address, PublishedProjectMarker.TryParse(f.Json)?.PackageId)).Where(f => f.PackageId != null).ToList();
    }

    // Two apps can ask for a name at the same time: the statement itself says who gets it.
    public async Task<AppAddress> GiveAsync(AppAddress wanted, IReadOnlyList<string> hosts, CancellationToken ct)
    {
        await DropAsync(wanted.ProjectId, wanted.EnvironmentId, ct).ConfigureAwait(false);

        foreach (var host in hosts)
        {
            var given = await repository.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO app_address (machine_id, project_id, environment_id, host, state) VALUES ({wanted.MachineId}, {wanted.ProjectId}, {wanted.EnvironmentId}, {host}, {AppHttpsStates.Waiting}) ON CONFLICT DO NOTHING", ct).ConfigureAwait(false);

            if (given == 1) break;
        }

        return await FindAsync(wanted.ProjectId, wanted.EnvironmentId, ct).ConfigureAwait(false);
    }

    public Task RecordAsync(int machineId, string host, HttpsAppState state, CancellationToken ct) => repository.ExecuteUpdateAsync<AppAddress>(a => a.MachineId == machineId && a.Host == host, s => s.SetProperty(a => a.State, state.State).SetProperty(a => a.ProblemCode, state.Code), ct);

    public Task DropAsync(int projectId, int environmentId, CancellationToken ct) => repository.ExecuteDeleteAsync<AppAddress>(a => a.ProjectId == projectId && a.EnvironmentId == environmentId, ct);

    public Task DropOnServerAsync(int machineId, string exceptUnder, CancellationToken ct)
    {
        var under = $".{exceptUnder}";

        return repository.ExecuteDeleteAsync<AppAddress>(a => a.MachineId == machineId && (exceptUnder == null || !a.Host.EndsWith(under)), ct);
    }
}
