using Squid.Core.Persistence.Entities.Deployments;

namespace Squid.Core.Services.Security;

public interface IVariableEncryptionService : IScopedDependency
{
    string EncryptAsync(string plainText, int variableSetId);

    /// <summary>Encrypts <paramref name="plainText"/> bound to the given <paramref name="context"/> (purpose + scope).</summary>
    string Encrypt(string plainText, EncryptionContext context);

    /// <summary>
    /// Encrypts <paramref name="plainText"/> using the V3 authenticated format (HKDF-SHA256 + AES-256-GCM with
    /// <paramref name="context"/> bound in KDF info and AAD) regardless of the global legacy <c>WriteFormat</c> toggle.
    /// Requires a strong active master key.
    /// </summary>
    string EncryptV3(string plainText, EncryptionContext context);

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

    /// <summary>Returns true when <paramref name="encryptedText"/> uses the V3 format under the active strong master key id.</summary>
    bool IsCurrentV3Key(string encryptedText);

    /// <summary>
    /// Exact SQL-pushable string prefixes matching every envelope produced under the active write format and active master key id.
    /// Allows background rewrap queries to exclude already-current rows in SQL without hydrating them into memory.
    /// </summary>
    IReadOnlyList<string> GetCurrentEnvelopeSqlPrefixes();

    /// <summary>
    /// Exact SQL-pushable string prefixes matching V3 envelopes stamped with the active strong master key id,
    /// or empty when the active master key is not strong enough for V3.
    /// </summary>
    IReadOnlyList<string> GetCurrentV3EnvelopeSqlPrefixes();
}
