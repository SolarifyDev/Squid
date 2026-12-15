using Npgsql;
using Squid.Core.Halibut.DataStreamStorage;

namespace Squid.Core.Services.Assistant.Conversations;

/// <summary>
/// Connections to the instance's own database for the assistant's stores, which write with raw SQL: a run's writes are compare-and-set on its attempt, and the claim is
/// <c>FOR UPDATE SKIP LOCKED</c>, neither of which a tracked entity expresses. Every call opens its own connection (pooled), so a worker's writes never share a transaction
/// with a request.
/// </summary>
public sealed class AssistantDb(ILifetimeScope scope) : ISingletonDependency
{
    private readonly Lazy<string> _connectionString = new(() => PostgresDataStreamPersistence.ReadConnectionString(scope));

    public async Task<NpgsqlConnection> OpenAsync(CancellationToken ct)
    {
        var connection = new NpgsqlConnection(_connectionString.Value);

        await connection.OpenAsync(ct).ConfigureAwait(false);

        return connection;
    }

    public static NpgsqlCommand Command(NpgsqlConnection connection, NpgsqlTransaction transaction, string sql, params object[] values)
    {
        var command = new NpgsqlCommand(sql, connection, transaction);

        foreach (var value in values) command.Parameters.Add(new NpgsqlParameter { Value = value ?? DBNull.Value });

        return command;
    }

    public async Task<int> ExecuteAsync(string sql, object[] values, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var command = Command(connection, null, sql, values);

        return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task<List<T>> QueryAsync<T>(string sql, object[] values, Func<NpgsqlDataReader, T> read, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);

        return await QueryAsync(connection, null, sql, values, read, ct).ConfigureAwait(false);
    }

    public static async Task<List<T>> QueryAsync<T>(NpgsqlConnection connection, NpgsqlTransaction transaction, string sql, object[] values, Func<NpgsqlDataReader, T> read, CancellationToken ct)
    {
        await using var command = Command(connection, transaction, sql, values);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var rows = new List<T>();

        while (await reader.ReadAsync(ct).ConfigureAwait(false)) rows.Add(read(reader));

        return rows;
    }

    public static async Task<int> ExecuteAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string sql, params object[] values)
    {
        await using var command = Command(connection, transaction, sql, values);

        return await command.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
    }
}
