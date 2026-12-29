using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Settings.Publishing;
using Squid.Message.Models.Machines;

namespace Squid.Core.Services.Publishing.Https;

public interface IServerHttpsStore : IScopedDependency
{
    /// <summary>Null when it is off.</summary>
    Task<ServerHttps> FindAsync(int machineId, CancellationToken ct);

    /// <summary>Notes what a person asked for, and answers its number; null when another request is still being worked on. <paramref name="wanted"/> has the domain, the state and the person.</summary>
    Task<int?> BeginAsync(ServerHttps wanted, CancellationToken ct);

    /// <summary>False when somebody asked for something else meanwhile.</summary>
    Task<bool> EndAsync(int machineId, int attempt, HttpsProxyAnswer answer, CancellationToken ct);

    /// <summary>Notes what a look at the web server found. An answer that says nothing of it leaves what is known, and so does one to an older list than the last.</summary>
    Task RecordLookAsync(int machineId, long revision, HttpsProxyAnswer answer, CancellationToken ct);
}

public sealed class ServerHttpsStore(IRepository repository, IUnitOfWork unitOfWork, HttpsProxySetting setting, TimeProvider time = null) : IServerHttpsStore
{
    internal static readonly string[] Working = [ServerHttpsStates.Starting, ServerHttpsStates.Stopping];

    public Task<ServerHttps> FindAsync(int machineId, CancellationToken ct) => repository.QueryNoTracking<ServerHttps>(h => h.MachineId == machineId).FirstOrDefaultAsync(ct);

    // The condition is in the statement itself, so of two requests at once only one is taken.
    public async Task<int?> BeginAsync(ServerHttps wanted, CancellationToken ct)
    {
        var known = await FindAsync(wanted.MachineId, ct).ConfigureAwait(false);

        if (known == null) return await InsertAsync(wanted, ct).ConfigureAwait(false);

        var lost = wanted.ChangedDate - setting.LostAfter;
        var attempt = known.Attempt + 1;
        var taken = await repository.ExecuteUpdateAsync<ServerHttps>(
            h => h.MachineId == wanted.MachineId && h.Attempt == known.Attempt && (!Working.Contains(h.State) || h.ChangedDate < lost),
            s => s.SetProperty(h => h.State, wanted.State).SetProperty(h => h.BaseDomain, wanted.BaseDomain).SetProperty(h => h.ResultCode, (string)null).SetProperty(h => h.ResultDetail, (string)null).SetProperty(h => h.WebServerCode, (string)null).SetProperty(h => h.WebServerDetail, (string)null).SetProperty(h => h.WebServerImage, (string)null).SetProperty(h => h.CheckedDate, (DateTimeOffset?)null).SetProperty(h => h.Attempt, attempt).SetProperty(h => h.ChangedBy, wanted.ChangedBy).SetProperty(h => h.ChangedDate, wanted.ChangedDate), ct).ConfigureAwait(false);

        return taken == 0 ? null : attempt;
    }

    public async Task<bool> EndAsync(int machineId, int attempt, HttpsProxyAnswer answer, CancellationToken ct)
    {
        if (answer.State == ServerHttpsStates.Off) return await repository.ExecuteDeleteAsync<ServerHttps>(h => h.MachineId == machineId && h.Attempt == attempt, ct).ConfigureAwait(false) > 0;

        return await repository.ExecuteUpdateAsync<ServerHttps>(h => h.MachineId == machineId && h.Attempt == attempt, s => s.SetProperty(h => h.State, answer.State).SetProperty(h => h.ResultCode, answer.Code).SetProperty(h => h.ResultDetail, answer.Detail), ct).ConfigureAwait(false) > 0;
    }

    public async Task RecordLookAsync(int machineId, long revision, HttpsProxyAnswer answer, CancellationToken ct)
    {
        if (answer.State != ServerHttpsStates.On && !ServerHttpsProblems.OfTheWebServer.Contains(answer.Code ?? string.Empty)) return;

        var now = (time ?? TimeProvider.System).GetUtcNow();

        await repository.ExecuteUpdateAsync<ServerHttps>(h => h.MachineId == machineId && h.AppsRevision == revision && h.State == ServerHttpsStates.On, s => s.SetProperty(h => h.WebServerCode, answer.Code).SetProperty(h => h.WebServerDetail, answer.Detail).SetProperty(h => h.WebServerImage, answer.Image).SetProperty(h => h.CheckedDate, now), ct).ConfigureAwait(false);
    }

    private async Task<int?> InsertAsync(ServerHttps wanted, CancellationToken ct)
    {
        wanted.Attempt = 1;

        try
        {
            await repository.InsertAsync(wanted, ct).ConfigureAwait(false);
            await unitOfWork.SaveChangesAsync(ct).ConfigureAwait(false);

            return wanted.Attempt;
        }
        catch (DbUpdateException ex) when (ex.InnerException is Npgsql.PostgresException { SqlState: Npgsql.PostgresErrorCodes.UniqueViolation })
        {
            return null;
        }
    }
}
