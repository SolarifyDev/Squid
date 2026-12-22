using Npgsql;
using Squid.Core.Persistence;

namespace Squid.Core.Services.Security.Rewrap;

/// <summary>
/// Cluster-wide non-blocking concurrency gate for <see cref="IAtRestRewrapService"/> so overlapping
/// Hangfire runs across replicas or slow migrations never perform redundant PBKDF2-600k decryption on the same rows.
/// </summary>
public interface IAtRestRewrapLock : IScopedDependency
{
    /// <summary>
    /// Attempts to acquire the cluster-wide rewrap lock without blocking.
    /// Returns an <see cref="IAsyncDisposable"/> handle when acquired, or <c>null</c> when another worker holds it.
    /// </summary>
    Task<IAsyncDisposable> TryAcquireAsync(CancellationToken cancellationToken = default);
}

public sealed class PostgresAtRestRewrapLock : IAtRestRewrapLock
{
    internal const int AdvisoryLockClass = 0x52455752; // "REWR"
    internal const int AdvisoryLockKey = 1;

    private const string TryLockSql = "SELECT pg_try_advisory_lock($1, $2)";
    private const string UnlockSql = "SELECT pg_advisory_unlock($1, $2)";

    private readonly string _connectionString;

    public PostgresAtRestRewrapLock(SquidDbContext db)
        : this(db?.Database.GetConnectionString())
    {
    }

    internal PostgresAtRestRewrapLock(string connectionString)
    {
        _connectionString = connectionString;
    }

    public async Task<IAsyncDisposable> TryAcquireAsync(CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(_connectionString))
            return NoOpLockHandle.Instance;

        var connection = new NpgsqlConnection(_connectionString);
        try
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

            await using var cmd = new NpgsqlCommand(TryLockSql, connection);
            cmd.Parameters.AddWithValue(AdvisoryLockClass);
            cmd.Parameters.AddWithValue(AdvisoryLockKey);

            var acquired = (bool)(await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) ?? false);
            if (!acquired)
            {
                await connection.DisposeAsync().ConfigureAwait(false);
                return null;
            }

            return new PostgresLockHandle(connection);
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private sealed class PostgresLockHandle(NpgsqlConnection connection) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            try
            {
                if (connection.State == System.Data.ConnectionState.Open)
                {
                    await using var cmd = new NpgsqlCommand(UnlockSql, connection);
                    cmd.Parameters.AddWithValue(AdvisoryLockClass);
                    cmd.Parameters.AddWithValue(AdvisoryLockKey);
                    await cmd.ExecuteScalarAsync().ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Failed to explicitly release PostgreSQL advisory lock for at-rest rewrap; closing connection will release it.");
            }
            finally
            {
                await connection.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private sealed class NoOpLockHandle : IAsyncDisposable
    {
        public static readonly NoOpLockHandle Instance = new();

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
