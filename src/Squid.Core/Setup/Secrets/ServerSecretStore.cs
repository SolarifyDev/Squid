using Npgsql;
using Squid.Core.Services.Security;

namespace Squid.Core.Setup.Secrets;

/// <summary>
/// Persists a secret the server generated for itself, one row per name in <c>server_secret</c>. Insert-if-absent then read back, so replicas
/// starting at the same moment each propose a value, one wins, and every replica returns the winner.
/// With a protector (the install has a usable master key) the row holds the at-rest envelope instead of the secret. Read-both: a plaintext row
/// is returned as it is and sealed in place by a compare-and-swap, so replicas that find it at the same moment cannot overwrite each other.
/// A row that cannot be opened (the master key was changed or removed) is replaced the same way: sessions signed with the old key end, startup does not.
/// </summary>
public static class ServerSecretStore
{
    /// <summary>The KDF scope of every stored secret; bound together with <see cref="EncryptionPurposes.ServerSecret"/> in V3 AAD.</summary>
    public const int KdfScope = 0;

    internal static readonly EncryptionContext Context = new(EncryptionPurposes.ServerSecret, KdfScope);

    private const int MaxReplaceAttempts = 3;
    private const string InsertSql = "INSERT INTO server_secret (name, value) VALUES ($1, $2) ON CONFLICT (name) DO NOTHING";
    private const string SelectSql = "SELECT value FROM server_secret WHERE name = $1";
    private const string SwapSql = "UPDATE server_secret SET value = $2 WHERE name = $1 AND value = $3";

    public static string GetOrCreate(string connectionString, string name, Func<string> generate, IAtRestSecretProtector protector = null)
    {
        using var connection = new NpgsqlConnection(connectionString);

        connection.Open();

        Execute(connection, InsertSql, name, Seal(generate(), protector));

        return Open(connection, name, protector, generate, MaxReplaceAttempts);
    }

    private static string Open(NpgsqlConnection connection, string name, IAtRestSecretProtector protector, Func<string> generate, int attemptsLeft)
    {
        var stored = (string)Execute(connection, SelectSql, name);

        if (!IsEnvelope(stored)) return SealStoredPlaintext(connection, name, stored, protector);

        if (TryUnseal(stored, protector, out var secret)) return secret;

        if (attemptsLeft == 0)
            throw new InvalidOperationException($"The stored secret '{name}' cannot be opened with the configured master key and could not be replaced");

        Log.Warning("The stored secret {SecretName} cannot be opened with the configured master key; replacing it, so anything signed with the old value is no longer valid", name);

        Execute(connection, SwapSql, name, Seal(generate(), protector), stored);

        return Open(connection, name, protector, generate, attemptsLeft - 1);
    }

    private static string SealStoredPlaintext(NpgsqlConnection connection, string name, string plaintext, IAtRestSecretProtector protector)
    {
        if (protector == null) return plaintext;

        Execute(connection, SwapSql, name, Seal(plaintext, protector), plaintext);

        return plaintext;
    }

    private static bool TryUnseal(string stored, IAtRestSecretProtector protector, out string secret)
    {
        secret = null;

        if (protector == null) return false;

        try
        {
            secret = protector.Unprotect(stored, Context);

            return true;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private static string Seal(string secret, IAtRestSecretProtector protector) => protector == null ? secret : protector.Protect(secret, Context);

    private static bool IsEnvelope(string value) => VariableEncryptionService.IsModernEnvelope(value);

    private static object Execute(NpgsqlConnection connection, string sql, params string[] parameters)
    {
        using var command = new NpgsqlCommand(sql, connection);

        foreach (var parameter in parameters) command.Parameters.Add(new NpgsqlParameter { Value = parameter });

        return command.ExecuteScalar();
    }
}
