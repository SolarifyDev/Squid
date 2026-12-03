using Npgsql;

namespace Squid.Core.Setup.Secrets;

/// <summary>
/// Persists a secret the server generated for itself, one row per name in <c>server_secret</c>. Insert-if-absent then read back, so replicas
/// starting at the same moment each propose a value, one wins, and every replica returns the winner.
/// </summary>
public static class ServerSecretStore
{
    private const string InsertSql = "INSERT INTO server_secret (name, value) VALUES ($1, $2) ON CONFLICT (name) DO NOTHING";
    private const string SelectSql = "SELECT value FROM server_secret WHERE name = $1";

    public static string GetOrCreate(string connectionString, string name, Func<string> generate)
    {
        using var connection = new NpgsqlConnection(connectionString);

        connection.Open();

        Execute(connection, InsertSql, name, generate());

        return (string)Execute(connection, SelectSql, name);
    }

    private static object Execute(NpgsqlConnection connection, string sql, params string[] parameters)
    {
        using var command = new NpgsqlCommand(sql, connection);

        foreach (var parameter in parameters) command.Parameters.Add(new NpgsqlParameter { Value = parameter });

        return command.ExecuteScalar();
    }
}
