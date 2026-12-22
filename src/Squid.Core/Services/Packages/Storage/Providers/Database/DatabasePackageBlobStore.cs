using System.Runtime.CompilerServices;
using System.Data;
using Npgsql;
using Squid.Core.Services.Packages.Storage.Exceptions;

namespace Squid.Core.Services.Packages.Storage.Providers.Database;

/// <summary>
/// Keeps blobs in the Squid database, as chunks (see <see cref="DatabaseBlobChunking"/>), once per distinct content. Every operation opens its own pooled connection, so the
/// store holds no state and any number of replicas can use the same database. <paramref name="storeNamespace"/> keeps the blobs of two database stores apart.
/// </summary>
public sealed class DatabasePackageBlobStore(string connectionString, string storeNamespace) : IPackageBlobStore
{
    public const string StoreKind = "Database";

    public string Kind => StoreKind;

    public string StoreNamespace { get; } = storeNamespace ?? string.Empty;

    /// <summary>The bytes stream into staged chunks and the key changes only in the commit that ends the write, so a reader sees the old blob or the new one, never a part.</summary>
    public async Task PutAsync(string key, Stream content, CancellationToken ct)
    {
        DatabaseBlobKey.EnsureValid(key);

        await new DatabaseBlobWriter(connectionString, StoreNamespace, key, content).RunAsync(ct).ConfigureAwait(false);
    }

    public async Task<Stream> OpenReadAsync(string key, CancellationToken ct)
    {
        DatabaseBlobKey.EnsureValid(key);

        var connection = new NpgsqlConnection(connectionString);

        try
        {
            await connection.OpenAsync(ct).ConfigureAwait(false);

            var transaction = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct).ConfigureAwait(false);

            return await OpenSnapshotAsync(key, connection, transaction, ct).ConfigureAwait(false);
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public async Task<bool> ExistsAsync(string key, CancellationToken ct)
    {
        DatabaseBlobKey.EnsureValid(key);

        await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var command = NewKeyCommand(DatabaseBlobSql.KeyExists, connection, null, key);

        return (bool)(await command.ExecuteScalarAsync(ct).ConfigureAwait(false))!;
    }

    public async Task DeleteAsync(string key, CancellationToken ct)
    {
        DatabaseBlobKey.EnsureValid(key);

        await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);

        await DatabaseBlobLock.AcquireAsync(connection, transaction, ct).ConfigureAwait(false);

        var removed = await DeleteKeyAsync(connection, transaction, key, ct).ConfigureAwait(false);

        if (removed != null) await DeleteContentIfUnreferencedAsync(connection, transaction, removed.Value, ct).ConfigureAwait(false);

        await transaction.CommitAsync(ct).ConfigureAwait(false);
    }

    public async IAsyncEnumerable<string> ListKeysAsync(string prefix, [EnumeratorCancellation] CancellationToken ct)
    {
        DatabaseBlobKey.EnsurePrefixValid(prefix);

        await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(DatabaseBlobSql.ListKeys, connection);

        command.Parameters.AddWithValue("store_namespace", StoreNamespace);
        command.Parameters.AddWithValue("prefix", prefix ?? string.Empty);

        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);

        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var key = reader.GetString(0);

            if (!DatabaseBlobKey.IsProbe(key)) yield return key;
        }
    }

    private async Task<Stream> OpenSnapshotAsync(string key, NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken ct)
    {
        await using var command = NewKeyCommand(DatabaseBlobSql.FindKeyForRead, connection, transaction, key);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);

        if (!await reader.ReadAsync(ct).ConfigureAwait(false))
            throw new PackageBlobNotFoundException(key);

        return new DatabaseBlobReadStream(connection, transaction, reader.GetGuid(0), reader.GetInt64(1));
    }

    private async Task<Guid?> DeleteKeyAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string key, CancellationToken ct)
    {
        await using var command = NewKeyCommand(DatabaseBlobSql.DeleteKey, connection, transaction, key);

        return await command.ExecuteScalarAsync(ct).ConfigureAwait(false) as Guid?;
    }

    private static async Task DeleteContentIfUnreferencedAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid contentId, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(DatabaseBlobSql.DeleteContentIfUnreferenced, connection, transaction);

        command.Parameters.AddWithValue("id", contentId);

        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private NpgsqlCommand NewKeyCommand(string sql, NpgsqlConnection connection, NpgsqlTransaction transaction, string key)
    {
        var command = new NpgsqlCommand(sql, connection, transaction);

        command.Parameters.AddWithValue("store_namespace", StoreNamespace);
        command.Parameters.AddWithValue("key", key);

        return command;
    }

    private async Task<NpgsqlConnection> OpenConnectionAsync(CancellationToken ct)
    {
        var connection = new NpgsqlConnection(connectionString);

        await connection.OpenAsync(ct).ConfigureAwait(false);

        return connection;
    }
}
