using System.Security.Cryptography;
using System.Text;
using System.Buffers.Binary;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Settings.Security;
using Squid.Message.Hardening;

namespace Squid.Core.Services.Security;

public class VariableEncryptionService : IVariableEncryptionService, IDisposable
{
    /// <summary>
    /// Env var that selects the enforcement mode for MasterKey validation.
    /// Follows the project-wide three-mode hardening pattern (CLAUDE.md
    /// §"Hardening Three-Mode Enforcement").
    ///
    /// <para>Recognised values: <c>off</c> / <c>warn</c> / <c>strict</c>.
    /// Default (unset / blank) is <see cref="EnforcementMode.Strict"/> — an empty /
    /// too-short / all-zero MasterKey is rejected at construction (the encryption service
    /// is scoped, so the throw surfaces on first use — the first deploy / secret operation —
    /// not at process boot) instead of silently encrypting under a recoverable key. Released
    /// deployments always configure a real key, so this never fires for them. Operators who
    /// deliberately run without at-rest protection opt out with <c>warn</c> (allow + log) or
    /// <c>off</c> (silent).</para>
    ///
    /// <para>Pinned literal — renaming breaks every operator who set the env
    /// var by its documented name. See
    /// <c>VariableEncryptionServiceMasterKeyTests.EnforcementEnvVar_ConstantNamePinned</c>.</para>
    /// </summary>
    public const string EnforcementEnvVar = "SQUID_MASTER_KEY_ENFORCEMENT";

    private const int RequiredKeyLengthBytes = 32;
    private const int MaxPreviousMasterKeys = 3;
    private readonly byte[] _masterKey;
    private readonly VariableKey[] _variableKeys;
    private int _disposed;
    private readonly string _encryptionPrefix = "SQUID_ENCRYPTED:";

    /// <summary>
    /// P1-B.10 V2 envelope prefix. Encrypts emitted by post-
    /// servers carry this prefix; decrypts on either prefix work.
    /// <para>Layout (after the prefix): <c>salt(16) || nonce(12) || tag(16)
    /// || ciphertext(var)</c>, base64-encoded as a whole.</para>
    /// </summary>
    internal const string EncryptionPrefixV2 = "SQUID_ENCRYPTED_V2:";

    /// <summary>Variable-only AES-GCM format. Generic EncryptAsync continues to emit V2.</summary>
    internal const string EncryptionPrefixV3 = "SQUID_ENCRYPTED_V3:";

    private const int VariableNonceSizeBytes = 12;
    private const int VariableTagSizeBytes = 16;
    private const int VariableKeySizeBytes = 32;
    private const int VariableKeyIdSizeBytes = 16;
    private static readonly byte[] VariableKeyDerivationInfo = Encoding.UTF8.GetBytes("Squid.VariableEncryption.VariableValue.AES-256-GCM.v3");
    private static readonly byte[] VariableValueAadPrefix = Encoding.UTF8.GetBytes("Squid.VariableEncryption.VariableValue.v3\0");

    /// <summary>
    /// PBKDF2-SHA256 iteration count for V2. OWASP 2023 recommendation.
    /// 60× the V1 baseline (10_000) — encrypt latency rises ~ms → ~tens-of-ms,
    /// acceptable for the deploy-step throughput where this runs.
    /// </summary>
    internal const int Pbkdf2IterationsV2 = 600_000;

    /// <summary>Per-payload random salt size (V2). 16 bytes is the standard.</summary>
    internal const int SaltSizeBytesV2 = 16;

    public VariableEncryptionService(SecuritySetting securitySetting)
    {
        _masterKey = ValidateMasterKey(securitySetting.MasterKey, ReadEnforcementMode());

        var keys = new List<byte[]> { _masterKey };
        try
        {
            var previousMasterKeys = securitySetting.PreviousMasterKeys;
            if (previousMasterKeys.Count > MaxPreviousMasterKeys)
                throw new InvalidOperationException($"At most {MaxPreviousMasterKeys} PreviousMasterKeys are supported.");

            foreach (var encodedKey in previousMasterKeys)
            {
                var previousKey = ValidateMasterKey(encodedKey, EnforcementMode.Strict);
                if (keys.Any(existing => CryptographicOperations.FixedTimeEquals(existing, previousKey)))
                {
                    CryptographicOperations.ZeroMemory(previousKey);
                    continue;
                }

                keys.Add(previousKey);
            }

            _variableKeys = keys.Select(key => new VariableKey(key)).ToArray();
            EnsureUniqueVariableKeyIds(_variableKeys);
        }
        catch
        {
            foreach (var key in keys) CryptographicOperations.ZeroMemory(key);
            throw;
        }
    }

    private static void EnsureUniqueVariableKeyIds(IReadOnlyList<VariableKey> keys)
    {
        for (var i = 0; i < keys.Count; i++)
        for (var j = i + 1; j < keys.Count; j++)
            if (CryptographicOperations.FixedTimeEquals(keys[i].KeyId, keys[j].KeyId))
                throw new InvalidOperationException("Configured MasterKeys produced a duplicate Variable encryption key identifier.");
    }

    /// <summary>
    /// Validates a base64-encoded master key and returns the decoded bytes.
    /// Called from the constructor and exposed <c>internal static</c> so the
    /// unit suite can exercise every (input × mode) cell without a full DI
    /// container.
    ///
    /// <para><b>Behaviour matrix</b>:</para>
    /// <list type="table">
    ///   <item><term>null / empty / whitespace</term>
    ///         <description>Off → return <c>byte[0]</c>; Warn → <c>byte[0]</c> +
    ///         warn; Strict → throw.</description></item>
    ///   <item><term>not valid base64</term>
    ///         <description>ALWAYS throw. No mode can save you — broken format
    ///         means no decoded key bytes exist for the crypto path.</description></item>
    ///   <item><term>decoded &lt; 32 bytes</term>
    ///         <description>Off → return decoded; Warn → decoded + warn;
    ///         Strict → throw.</description></item>
    ///   <item><term>all-zero bytes</term>
    ///         <description>Off → return decoded; Warn → decoded + warn;
    ///         Strict → throw.</description></item>
    ///   <item><term>valid (32+ random non-zero bytes)</term>
    ///         <description>All modes return decoded bytes silently.</description></item>
    /// </list>
    /// </summary>
    internal static byte[] ValidateMasterKey(string? rawBase64, EnforcementMode mode)
    {
        const string settingPath = "Security:VariableEncryption:MasterKey";

        if (string.IsNullOrWhiteSpace(rawBase64))
            return EnforceEmpty(mode, settingPath);

        var decoded = TryDecodeBase64OrThrow(rawBase64, settingPath);

        if (decoded.Length < RequiredKeyLengthBytes)
            return EnforceTooShort(mode, decoded, settingPath);

        if (IsAllZero(decoded))
            return EnforceAllZero(mode, decoded, settingPath);

        return decoded;
    }

    private static byte[] EnforceEmpty(EnforcementMode mode, string settingPath)
    {
        switch (mode)
        {
            case EnforcementMode.Off:
                return Array.Empty<byte>();

            case EnforcementMode.Warn:
                Log.Warning(
                    "MasterKey is empty (config path {SettingPath}). Proceeding with a 0-byte key — " +
                    "every encrypted variable is recoverable from a DB dump without the key. " +
                    "Backward-compat mode; set {EnvVar}=strict to refuse start, or fix MasterKey to " +
                    "a base64-encoded 32-byte random value (`openssl rand -base64 32`).",
                    settingPath, EnforcementEnvVar);
                return Array.Empty<byte>();

            case EnforcementMode.Strict:
                throw new InvalidOperationException(
                    $"MasterKey is empty or missing. Set {settingPath} in appsettings.json to a " +
                    "base64-encoded 32-byte random value (e.g. `openssl rand -base64 32`). " +
                    $"To suppress this rejection, set {EnforcementEnvVar}=warn (allow + log warning) " +
                    $"or {EnforcementEnvVar}=off (silent).");

            default:
                throw new ArgumentOutOfRangeException(nameof(mode), mode, "Unrecognised EnforcementMode");
        }
    }

    private static byte[] TryDecodeBase64OrThrow(string rawBase64, string settingPath)
    {
        try
        {
            return Convert.FromBase64String(rawBase64);
        }
        catch (FormatException ex)
        {
            // Always throw on malformed input — no enforcement mode can recover
            // because there are no decoded key bytes to use. Mode only matters
            // when there's a "valid-but-insecure" choice between accept and reject.
            throw new InvalidOperationException(
                $"MasterKey at {settingPath} is not valid base64 — it could not be decoded. Use a " +
                "base64-encoded 32-byte value (e.g. `openssl rand -base64 32`). This rejection is " +
                "unconditional regardless of the enforcement mode.",
                ex);
        }
    }

    private static byte[] EnforceTooShort(EnforcementMode mode, byte[] decoded, string settingPath)
    {
        switch (mode)
        {
            case EnforcementMode.Off:
                return decoded;

            case EnforcementMode.Warn:
                Log.Warning(
                    "MasterKey at {SettingPath} decodes to {Actual} bytes (recommended ≥ {Required}). " +
                    "Proceeding with the short key — KDF still derives a 32-byte working key but the " +
                    "input entropy is reduced. Backward-compat mode; set {EnvVar}=strict to refuse " +
                    "start, or regenerate with `openssl rand -base64 32`.",
                    settingPath, decoded.Length, RequiredKeyLengthBytes, EnforcementEnvVar);
                return decoded;

            case EnforcementMode.Strict:
                throw new InvalidOperationException(
                    $"MasterKey at {settingPath} decodes to {decoded.Length} bytes; at least " +
                    $"{RequiredKeyLengthBytes} bytes are required for AES-256 key derivation. " +
                    $"Regenerate with `openssl rand -base64 32`. To suppress this rejection, set " +
                    $"{EnforcementEnvVar}=warn (allow + log) or {EnforcementEnvVar}=off (silent).");

            default:
                throw new ArgumentOutOfRangeException(nameof(mode), mode, "Unrecognised EnforcementMode");
        }
    }

    private static byte[] EnforceAllZero(EnforcementMode mode, byte[] decoded, string settingPath)
    {
        switch (mode)
        {
            case EnforcementMode.Off:
                return decoded;

            case EnforcementMode.Warn:
                Log.Warning(
                    "MasterKey at {SettingPath} is all-zero bytes — recognisable to an attacker without " +
                    "needing the key, making DB-dump offline recovery trivial. Backward-compat mode " +
                    "(typically the committed appsettings default). Set {EnvVar}=strict to refuse start, " +
                    "or regenerate with `openssl rand -base64 32`.",
                    settingPath, EnforcementEnvVar);
                return decoded;

            case EnforcementMode.Strict:
                throw new InvalidOperationException(
                    $"MasterKey at {settingPath} is all-zero bytes — identifiable by any attacker " +
                    "without knowing the key. Regenerate with `openssl rand -base64 32` and set " +
                    $"{settingPath} in your deployment config. To suppress this rejection, set " +
                    $"{EnforcementEnvVar}=warn (allow + log) or {EnforcementEnvVar}=off (silent).");

            default:
                throw new ArgumentOutOfRangeException(nameof(mode), mode, "Unrecognised EnforcementMode");
        }
    }

    private static bool IsAllZero(byte[] bytes)
    {
        for (var i = 0; i < bytes.Length; i++)
            if (bytes[i] != 0) return false;

        return true;
    }

    private static EnforcementMode ReadEnforcementMode()
        // Default STRICT: an empty / too-short / all-zero MasterKey is rejected at construction (this
        // service is scoped, so the throw surfaces on first use — first deploy / secret operation — not at
        // process boot) rather than silently encrypting under a recoverable key. Released deployments always
        // configure a real key, so this never fires for them; it only catches a genuine misconfiguration
        // (key never set). Operators who deliberately run without at-rest protection opt out with
        // SQUID_MASTER_KEY_ENFORCEMENT=warn|off.
        // Scoped to MasterKey only — the shared EnforcementModeReader.Read default stays Warn, so other
        // hardening consumers (cert validation, sensitive-variable decrypt) are unaffected.
        => EnforcementModeReader.Read(EnforcementEnvVar, EnforcementMode.Strict);

    public string EncryptAsync(string plainText, int variableSetId)
    {
        if (string.IsNullOrEmpty(plainText))
            return plainText;

        try
        {
            ThrowIfDisposed();
            // P1-B.10: always emit V2. Random per-payload salt +
            // 600k PBKDF2 iters = OWASP-aligned. Existing V1 ciphertexts
            // remain readable via the dual-format decrypt path; new writes
            // upgrade naturally as variables are saved.
            var salt = RandomNumberGenerator.GetBytes(SaltSizeBytesV2);
            var derivedKey = DeriveKeyV2(_masterKey, salt);
            byte[] nonce;
            byte[] tag;
            byte[] ciphertext;
            try
            {
                (nonce, tag, ciphertext) = EncryptWithAesGcmRaw(plainText, derivedKey);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(derivedKey);
            }

            var envelope = new byte[salt.Length + nonce.Length + tag.Length + ciphertext.Length];
            Buffer.BlockCopy(salt, 0, envelope, 0, salt.Length);
            Buffer.BlockCopy(nonce, 0, envelope, salt.Length, nonce.Length);
            Buffer.BlockCopy(tag, 0, envelope, salt.Length + nonce.Length, tag.Length);
            Buffer.BlockCopy(ciphertext, 0, envelope, salt.Length + nonce.Length + tag.Length, ciphertext.Length);

            var result = $"{EncryptionPrefixV2}{Convert.ToBase64String(envelope)}";

            // P1-B.5: Debug not Information.
            Log.Debug("Successfully encrypted variable for VariableSet {VariableSetId}", variableSetId);
            return result;
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"Failed to encrypt variable for VariableSet {variableSetId}", ex);
        }
    }

    /// <summary>
    /// Encrypts a persisted sensitive Variable value using a Variable-only HKDF-derived AES-256 key.
    /// Unlike the generic envelope, the key is derived once per scoped service rather than with PBKDF2 per value.
    /// </summary>
    public string EncryptVariableValue(string plainText, int variableSetId)
    {
        if (string.IsNullOrEmpty(plainText)) return plainText;

        try
        {
            ThrowIfDisposed();
            var currentKey = _variableKeys[0];
            var plaintext = Encoding.UTF8.GetBytes(plainText);
            var nonce = RandomNumberGenerator.GetBytes(VariableNonceSizeBytes);
            var tag = new byte[VariableTagSizeBytes];
            var ciphertext = new byte[plaintext.Length];
            var associatedData = CreateVariableValueAssociatedData(variableSetId, currentKey.KeyId);

            using var aes = new AesGcm(currentKey.EncryptionKey, VariableTagSizeBytes);
            aes.Encrypt(nonce, plaintext, ciphertext, tag, associatedData);

            // V3 layout: key id(16) || nonce(12) || tag(16) || ciphertext.
            var envelope = new byte[currentKey.KeyId.Length + nonce.Length + tag.Length + ciphertext.Length];
            Buffer.BlockCopy(currentKey.KeyId, 0, envelope, 0, currentKey.KeyId.Length);
            Buffer.BlockCopy(nonce, 0, envelope, currentKey.KeyId.Length, nonce.Length);
            Buffer.BlockCopy(tag, 0, envelope, currentKey.KeyId.Length + nonce.Length, tag.Length);
            Buffer.BlockCopy(ciphertext, 0, envelope, currentKey.KeyId.Length + nonce.Length + tag.Length, ciphertext.Length);

            Log.Debug("Successfully encrypted variable for VariableSet {VariableSetId}", variableSetId);
            return $"{EncryptionPrefixV3}{Convert.ToBase64String(envelope)}";
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"Failed to encrypt variable for VariableSet {variableSetId}", ex);
        }
    }

    /// <summary>Read-both variable value decrypt: V3 selects a cached key by id; legacy V1/V2 try the configured key ring.</summary>
    public string DecryptVariableValue(string encryptedText, int variableSetId)
    {
        if (string.IsNullOrEmpty(encryptedText) || !IsValidVariableEncryptedValue(encryptedText))
            return encryptedText;

        try
        {
            ThrowIfDisposed();
            if (!encryptedText.StartsWith(EncryptionPrefixV3, StringComparison.Ordinal))
                return DecryptVariableLegacy(encryptedText, variableSetId);

            var envelope = Convert.FromBase64String(encryptedText[EncryptionPrefixV3.Length..]);
            var minimumSize = VariableKeyIdSizeBytes + VariableNonceSizeBytes + VariableTagSizeBytes;
            if (envelope.Length < minimumSize)
                throw new ArgumentException($"V3 envelope too short ({envelope.Length} bytes); expected ≥ {minimumSize}.");

            var keyId = envelope.AsSpan(0, VariableKeyIdSizeBytes).ToArray();
            var key = _variableKeys.FirstOrDefault(candidate => CryptographicOperations.FixedTimeEquals(candidate.KeyId, keyId));
            if (key == null)
                throw new CryptographicException("Variable encryption key id is not present in the configured key ring.");

            var nonceOffset = VariableKeyIdSizeBytes;
            var tagOffset = nonceOffset + VariableNonceSizeBytes;
            var ciphertextOffset = tagOffset + VariableTagSizeBytes;
            var nonce = envelope.AsSpan(nonceOffset, VariableNonceSizeBytes);
            var tag = envelope.AsSpan(tagOffset, VariableTagSizeBytes);
            var ciphertext = envelope.AsSpan(ciphertextOffset);
            var plaintext = new byte[ciphertext.Length];
            var associatedData = CreateVariableValueAssociatedData(variableSetId, keyId);

            using var aes = new AesGcm(key.EncryptionKey, VariableTagSizeBytes);
            aes.Decrypt(nonce, ciphertext, tag, plaintext, associatedData);
            return Encoding.UTF8.GetString(plaintext);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"Failed to decrypt variable for VariableSet {variableSetId}", ex);
        }
    }

    public Task<string> DecryptVariableValueAsync(string encryptedText, int variableSetId)
        => Task.FromResult(DecryptVariableValue(encryptedText, variableSetId));

    private static byte[] DeriveVariableEncryptionKey(byte[] masterKey)
    {
        if (masterKey.Length < RequiredKeyLengthBytes || IsAllZero(masterKey))
            throw new InvalidOperationException(
                $"Variable encryption requires a non-zero MasterKey of at least {RequiredKeyLengthBytes} bytes. " +
                $"Set Security:VariableEncryption:MasterKey to a base64-encoded random key; {EnforcementEnvVar}=warn/off does not disable this requirement for Variable values.");

        return HKDF.DeriveKey(
            HashAlgorithmName.SHA256,
            masterKey,
            VariableKeySizeBytes,
            salt: null,
            info: VariableKeyDerivationInfo);
    }

    private static byte[] CreateVariableValueAssociatedData(int variableSetId, ReadOnlySpan<byte> keyId)
    {
        var associatedData = new byte[VariableValueAadPrefix.Length + keyId.Length + sizeof(int)];
        Buffer.BlockCopy(VariableValueAadPrefix, 0, associatedData, 0, VariableValueAadPrefix.Length);
        keyId.CopyTo(associatedData.AsSpan(VariableValueAadPrefix.Length));
        BinaryPrimitives.WriteInt32BigEndian(associatedData.AsSpan(VariableValueAadPrefix.Length + keyId.Length), variableSetId);
        return associatedData;
    }

    private string DecryptVariableLegacy(string encryptedText, int variableSetId)
    {
        foreach (var key in _variableKeys) EnsureVariableMasterKeyIsValid(key.MasterKey);

        return DecryptWithConfiguredMasterKeys(encryptedText, variableSetId);
    }

    private string DecryptWithConfiguredMasterKeys(string encryptedText, int variableSetId)
    {
        CryptographicException lastFailure = null;
        foreach (var key in _variableKeys)
        {
            try
            {
                return DecryptWithMasterKey(encryptedText, variableSetId, key.MasterKey);
            }
            catch (CryptographicException ex)
            {
                lastFailure = ex;
            }
        }

        throw new CryptographicException("Ciphertext could not be authenticated with any configured MasterKey.", lastFailure);
    }

    private void ThrowIfDisposed()
    {
        if (Volatile.Read(ref _disposed) != 0) throw new ObjectDisposedException(nameof(VariableEncryptionService));
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        foreach (var key in _variableKeys) key.Dispose();
    }

    private sealed class VariableKey(byte[] masterKey) : IDisposable
    {
        private readonly Lazy<byte[]> _encryptionKey = new(() => DeriveVariableEncryptionKey(masterKey), LazyThreadSafetyMode.ExecutionAndPublication);

        public byte[] MasterKey { get; } = masterKey;
        public byte[] KeyId { get; } = SHA256.HashData(masterKey)[..VariableKeyIdSizeBytes];
        public byte[] EncryptionKey => _encryptionKey.Value;

        public void Dispose()
        {
            CryptographicOperations.ZeroMemory(MasterKey);
            if (_encryptionKey.IsValueCreated)
                CryptographicOperations.ZeroMemory(_encryptionKey.Value);
        }
    }

    private static void EnsureVariableMasterKeyIsValid(byte[] masterKey)
    {
        if (masterKey.Length < RequiredKeyLengthBytes || IsAllZero(masterKey))
            throw new InvalidOperationException(
                $"Variable encryption requires a non-zero MasterKey of at least {RequiredKeyLengthBytes} bytes. " +
                $"Set Security:VariableEncryption:MasterKey to a base64-encoded random key; {EnforcementEnvVar}=warn/off does not disable this requirement for Variable values.");
    }

    private static bool IsValidVariableEncryptedValue(string encryptedText)
        => encryptedText.StartsWith(EncryptionPrefixV3, StringComparison.Ordinal)
            || encryptedText.StartsWith(EncryptionPrefixV2, StringComparison.Ordinal)
            || encryptedText.StartsWith("SQUID_ENCRYPTED:", StringComparison.Ordinal);

    // DecryptAsync's work is entirely synchronous CPU (AES-GCM + PBKDF2 — no I/O), so it delegates to
    // this sync core. Callers on a synchronous path (e.g. IEndpointVariableContributor.ContributeVariables)
    // can decrypt without forcing their signatures async. The "Async" name is kept for the existing API.
    public Task<string> DecryptAsync(string encryptedText, int variableSetId)
        => Task.FromResult(Decrypt(encryptedText, variableSetId));

    public string Decrypt(string encryptedText, int variableSetId)
    {
        if (string.IsNullOrEmpty(encryptedText) || !IsValidEncryptedValue(encryptedText))
            return encryptedText;

        try
        {
            ThrowIfDisposed();
            var plainText = DecryptWithConfiguredMasterKeys(encryptedText, variableSetId);

            Log.Debug("Successfully decrypted variable for VariableSet {VariableSetId}", variableSetId);
            return plainText;
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"Failed to decrypt variable for VariableSet {variableSetId}", ex);
        }
    }

    private string DecryptWithMasterKey(string encryptedText, int variableSetId, byte[] masterKey)
    {
        if (encryptedText.StartsWith(EncryptionPrefixV2, StringComparison.Ordinal))
            return DecryptV2(encryptedText, masterKey);

        // V1 legacy path: deterministic salt from VariableSetId, 10k iterations.
        var base64Data = encryptedText.Substring(_encryptionPrefix.Length);
        var encryptedData = Convert.FromBase64String(base64Data);
        var derivedKey = DeriveKey(masterKey, variableSetId);
        try
        {
            return DecryptWithAesGcm(encryptedData, derivedKey);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(derivedKey);
        }
    }

    private static string DecryptV2(string encryptedText, byte[] masterKey)
    {
        var base64Data = encryptedText.Substring(EncryptionPrefixV2.Length);
        var envelope = Convert.FromBase64String(base64Data);

        // V2 layout: salt(16) || nonce(12) || tag(16) || ciphertext(var)
        const int minSize = SaltSizeBytesV2 + 12 + 16;
        if (envelope.Length < minSize)
            throw new ArgumentException($"V2 envelope too short ({envelope.Length} bytes); expected ≥ {minSize}.");

        var salt = new byte[SaltSizeBytesV2];
        var nonce = new byte[12];
        var tag = new byte[16];
        var ciphertext = new byte[envelope.Length - minSize];

        Buffer.BlockCopy(envelope, 0, salt, 0, SaltSizeBytesV2);
        Buffer.BlockCopy(envelope, SaltSizeBytesV2, nonce, 0, 12);
        Buffer.BlockCopy(envelope, SaltSizeBytesV2 + 12, tag, 0, 16);
        Buffer.BlockCopy(envelope, minSize, ciphertext, 0, ciphertext.Length);

        var derivedKey = DeriveKeyV2(masterKey, salt);
        try
        {
            var plainBytes = new byte[ciphertext.Length];
            using var aes = new AesGcm(derivedKey, 16);
            aes.Decrypt(nonce, ciphertext, tag, plainBytes);
            return Encoding.UTF8.GetString(plainBytes);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(derivedKey);
        }
    }

    private static (byte[] Nonce, byte[] Tag, byte[] Ciphertext) EncryptWithAesGcmRaw(string plainText, byte[] key)
    {
        var plainBytes = Encoding.UTF8.GetBytes(plainText);
        var nonce = RandomNumberGenerator.GetBytes(12);
        var tag = new byte[16];
        var ciphertext = new byte[plainBytes.Length];

        using var aes = new AesGcm(key, 16);
        aes.Encrypt(nonce, plainBytes, ciphertext, tag);
        return (nonce, tag, ciphertext);
    }

    public Task<List<Variable>> EncryptSensitiveVariablesAsync(
        List<Variable> variables,
        int variableSetId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var result = new List<Variable>(variables.Count);
        foreach (var variable in variables)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var copy = new Variable
            {
                Id = variable.Id,
                VariableSetId = variable.VariableSetId,
                Name = variable.Name,
                Description = variable.Description,
                Type = variable.Type,
                IsSensitive = variable.IsSensitive,
                SortOrder = variable.SortOrder,
                LastModifiedDate = variable.LastModifiedDate,
                LastModifiedBy = variable.LastModifiedBy,
                PromptLabel = variable.PromptLabel,
                PromptDescription = variable.PromptDescription,
                PromptRequired = variable.PromptRequired,
                Value = variable.Value
            };

            if (copy.IsSensitive && !string.IsNullOrEmpty(copy.Value))
                copy.Value = EncryptVariableValue(copy.Value, variableSetId);

            result.Add(copy);
        }

        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(result);
    }

    public async Task<List<Variable>> DecryptSensitiveVariablesAsync(
        List<Variable> variables, 
        int variableSetId)
    {
        var result = new List<Variable>();
        
        foreach (var variable in variables)
        {
            var decryptedVariable = new Variable
            {
                Id = variable.Id,
                VariableSetId = variable.VariableSetId,
                Name = variable.Name,
                Description = variable.Description,
                Type = variable.Type,
                IsSensitive = variable.IsSensitive,
                SortOrder = variable.SortOrder,
                LastModifiedDate = variable.LastModifiedDate,
                LastModifiedBy = variable.LastModifiedBy,
                PromptLabel = variable.PromptLabel,
                PromptDescription = variable.PromptDescription,
                PromptRequired = variable.PromptRequired,
                Value = variable.IsSensitive 
                    ? await DecryptVariableValueAsync(variable.Value, variableSetId)
                    : variable.Value
            };
            
            result.Add(decryptedVariable);
        }
        
        return result;
    }

    public bool IsValidEncryptedValue(string encryptedText)
    {
        if (string.IsNullOrEmpty(encryptedText)) return false;
        // V2 must be checked FIRST since "SQUID_ENCRYPTED:" is a prefix of
        // "SQUID_ENCRYPTED_V2:" — wait, no, it's ":" vs "_V2:" so neither is
        // a prefix of the other. Order doesn't matter for correctness here.
        return encryptedText.StartsWith(EncryptionPrefixV2, StringComparison.Ordinal)
            || encryptedText.StartsWith(_encryptionPrefix, StringComparison.Ordinal);
    }

    /// <summary>
    /// Legacy V1 KDF — deterministic salt from variableSetId, 10k iters.
    /// Kept ONLY to read ciphertexts. Never used for new writes.
    /// </summary>
    private static byte[] DeriveKey(byte[] masterKey, int variableSetId)
    {
        var salt = BitConverter.GetBytes(variableSetId);
        Array.Resize(ref salt, 16);

        using var pbkdf2 = new Rfc2898DeriveBytes(masterKey, salt, 10000, HashAlgorithmName.SHA256);
        return pbkdf2.GetBytes(32);
    }

    /// <summary>
    /// P1-B.10 V2 KDF: random per-payload salt (caller-supplied,
    /// drawn from <see cref="RandomNumberGenerator"/>), 600k PBKDF2-SHA256
    /// iters (OWASP 2023). 32-byte output for AES-256.
    /// </summary>
    internal static byte[] DeriveKeyV2(byte[] masterKey, byte[] salt)
    {
        using var pbkdf2 = new Rfc2898DeriveBytes(masterKey, salt, Pbkdf2IterationsV2, HashAlgorithmName.SHA256);
        return pbkdf2.GetBytes(32);
    }

    private static byte[] EncryptWithAesGcm(string plainText, byte[] key)
    {
        var plainBytes = Encoding.UTF8.GetBytes(plainText);
        var nonce = new byte[12];
        var ciphertext = new byte[plainBytes.Length];
        var tag = new byte[16];
        
        using var rng = RandomNumberGenerator.Create();
        rng.GetBytes(nonce);
        
        using var aes = new AesGcm(key);
        aes.Encrypt(nonce, plainBytes, ciphertext, tag);
        

        var result = new byte[nonce.Length + tag.Length + ciphertext.Length];
        Buffer.BlockCopy(nonce, 0, result, 0, nonce.Length);
        Buffer.BlockCopy(tag, 0, result, nonce.Length, tag.Length);
        Buffer.BlockCopy(ciphertext, 0, result, nonce.Length + tag.Length, ciphertext.Length);
        
        return result;
    }

    private static string DecryptWithAesGcm(byte[] encryptedData, byte[] key)
    {
        if (encryptedData.Length < 28)
            throw new ArgumentException("Invalid encrypted data length");
        
        var nonce = new byte[12];
        var tag = new byte[16];
        var ciphertext = new byte[encryptedData.Length - 28];
        
        Buffer.BlockCopy(encryptedData, 0, nonce, 0, 12);
        Buffer.BlockCopy(encryptedData, 12, tag, 0, 16);
        Buffer.BlockCopy(encryptedData, 28, ciphertext, 0, ciphertext.Length);
        
        var plainBytes = new byte[ciphertext.Length];
        
        using var aes = new AesGcm(key);
        aes.Decrypt(nonce, ciphertext, tag, plainBytes);
        
        return Encoding.UTF8.GetString(plainBytes);
    }
}
