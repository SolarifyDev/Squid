using Npgsql;

namespace Squid.Core.Services.Packages.Storage.Providers.Database;

/// <summary>The cluster-wide publish lock: a transaction-scoped advisory lock, released with the transaction (commit, rollback or a dropped connection).</summary>
internal static class DatabaseBlobLock
{
    public static async Task AcquireAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(DatabaseBlobSql.AcquirePublishLock, connection, transaction);

        command.Parameters.AddWithValue("lock_class", DatabaseBlobSql.PublishLockClass);
        command.Parameters.AddWithValue("lock_key", DatabaseBlobSql.PublishLockKey);

        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }
}
