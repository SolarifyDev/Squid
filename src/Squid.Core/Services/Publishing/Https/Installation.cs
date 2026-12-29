using Squid.Core.Persistence.Db;

namespace Squid.Core.Services.Publishing.Https;

/// <summary>What tells this installation of Squid from others, for what it leaves on servers they may share.</summary>
public interface IInstallation : IScopedDependency
{
    /// <summary>Made the first time, and the same from then on.</summary>
    Task<string> GetIdAsync(CancellationToken ct);
}

public sealed class Installation(IRepository repository) : IInstallation
{
    public async Task<string> GetIdAsync(CancellationToken ct)
    {
        await repository.Database.ExecuteSqlRawAsync("INSERT INTO installation (id, uid) VALUES (1, {0}) ON CONFLICT (id) DO NOTHING", [Guid.NewGuid().ToString("N")], ct).ConfigureAwait(false);

        return await repository.Database.SqlQueryRaw<string>("SELECT uid AS \"Value\" FROM installation").SingleAsync(ct).ConfigureAwait(false);
    }
}
