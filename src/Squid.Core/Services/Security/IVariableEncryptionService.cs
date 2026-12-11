using Squid.Core.Persistence.Entities.Deployments;

namespace Squid.Core.Services.Security;

public interface IVariableEncryptionService : IScopedDependency
{
    string EncryptAsync(string plainText, int variableSetId);

    /// <summary>Encrypts <paramref name="plainText"/> bound to the given <paramref name="context"/> (purpose + scope).</summary>
    string Encrypt(string plainText, EncryptionContext context);

    Task<string> DecryptAsync(string encryptedText, int variableSetId);

    Task<string> DecryptAsync(string encryptedText, EncryptionContext context);

    /// <summary>Synchronous decrypt — DecryptAsync's work is pure CPU (AES-GCM + KDF, no I/O), so
    /// callers on a sync path can decrypt without an async signature. Read-both: a value lacking the
    /// envelope prefix (legacy plaintext) is returned verbatim.</summary>
    string Decrypt(string encryptedText, int variableSetId);

    string Decrypt(string encryptedText, EncryptionContext context);

    Task<List<Variable>> EncryptSensitiveVariablesAsync(
        List<Variable> variables,
        int variableSetId,
        CancellationToken cancellationToken = default);

    Task<List<Variable>> DecryptSensitiveVariablesAsync(
        List<Variable> variables,
        int variableSetId,
        CancellationToken cancellationToken = default);

    /// <summary>Decrypts sensitive variables across one or more variable sets in a single parallel batch using each variable's <see cref="Variable.VariableSetId"/>.</summary>
    Task<List<Variable>> DecryptSensitiveVariablesAsync(
        List<Variable> variables,
        CancellationToken cancellationToken = default);

    bool IsValidEncryptedValue(string encryptedText);

    /// <summary>Returns true when <paramref name="encryptedText"/> already uses the active write format and active master key id.</summary>
    bool IsCurrentFormatAndKey(string encryptedText);

    /// <summary>
    /// Exact SQL-pushable string prefixes matching every envelope produced under the active write format and active master key id.
    /// Allows background rewrap queries to exclude already-current rows in SQL without hydrating them into memory.
    /// </summary>
    IReadOnlyList<string> GetCurrentEnvelopeSqlPrefixes();
}
