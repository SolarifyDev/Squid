using Squid.Core.Persistence.Db;

namespace Squid.Core.Services.Authorization;

/// <summary>
/// Runs a change of who holds which role as one transaction, one change at a time on every server: what <see cref="IRoleGivingGuard"/> decided by is still so when the change is written, nobody
/// reads a scope half replaced, and a change that fails leaves everything as it was.
/// </summary>
public interface IRoleGivingTransaction : IScopedDependency
{
    Task<T> RunAsync<T>(Func<Task<T>> change, CancellationToken ct);
}

public sealed class RoleGivingTransaction(IRepository repository) : IRoleGivingTransaction
{
    /// <summary>This lock's own key, so it never meets another feature's advisory lock.</summary>
    public const long LockKey = 0x526F6C6547697665;

    public async Task<T> RunAsync<T>(Func<Task<T>> change, CancellationToken ct)
    {
        await using var transaction = await repository.Database.BeginTransactionAsync(ct).ConfigureAwait(false);

        try
        {
            await repository.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock({LockKey})", ct).ConfigureAwait(false);

            var result = await change().ConfigureAwait(false);

            await transaction.CommitAsync(ct).ConfigureAwait(false);

            return result;
        }
        catch
        {
            repository.ClearChangeTracker();
            throw;
        }
    }
}
