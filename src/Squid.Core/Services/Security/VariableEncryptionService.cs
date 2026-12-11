using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Settings.Security;
using Squid.Message.Hardening;

namespace Squid.Core.Services.Security;

public class VariableEncryptionService : IVariableEncryptionService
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
    private const int NonceSizeBytes = 12;
    private const int TagSizeBytes = 16;
    private const int DerivedKeySizeBytes = 32;

    private readonly byte[] _masterKey;
    private readonly SecuritySetting _securitySetting;
    private readonly bool _emitV2Writes;
    private readonly string _encryptionPrefix = "SQUID_ENCRYPTED:";

    /// <summary>
    /// P1-B.10 V2 envelope prefix (random 16-byte salt + 600k PBKDF2-SHA256).
    /// Remains readable via dual/multi-format decrypt and selectable via <see cref="SecuritySetting.WriteFormat"/>.
    /// <para>Layout (after the prefix): <c>salt(16) || nonce(12) || tag(16)
    /// || ciphertext(var)</c>, base64-encoded as a whole.</para>
    /// </summary>
    internal const string EncryptionPrefixV2 = "SQUID_ENCRYPTED_V2:";

    /// <summary>
    /// V3 envelope prefix (per-payload random 16-byte salt + HKDF-SHA256 + AES-256-GCM with scope-bound AAD).
    /// <para>Layout (after the prefix): <c>version(1) || salt(16) || nonce(12) || tag(16)
    /// || ciphertext(var)</c>, base64-encoded as a whole.</para>
    /// </summary>
    internal const string EncryptionPrefixV3 = "SQUID_ENCRYPTED_V3:";

    internal const byte EnvelopeVersionV3 = 1;
    internal const int SaltSizeBytesV3 = 16;

    private static readonly byte[] HkdfInfoPrefixV3 = Encoding.UTF8.GetBytes("Squid.VariableEncryption.AES-256-GCM.v3\0");
    private static readonly byte[] AadPrefixV3 = Encoding.UTF8.GetBytes("Squid.VariableEncryption.v3\0");

    /// <summary>
    /// PBKDF2-SHA256 iteration count for V2. OWASP 2023 recommendation.
    /// Kept for reading existing V2 ciphertexts and optional rolling-upgrade V2 writes.
    /// </summary>
    internal const int Pbkdf2IterationsV2 = 600_000;

    /// <summary>Per-payload random salt size (V2). 16 bytes is the standard.</summary>
    internal const int SaltSizeBytesV2 = 16;

    public VariableEncryptionService(SecuritySetting securitySetting)
    {
        _securitySetting = securitySetting;
        _masterKey = ValidateMasterKey(_securitySetting.MasterKey, ReadEnforcementMode());
        _emitV2Writes = ResolveEmitV2Writes(_securitySetting.WriteFormat);
    }

    private static bool ResolveEmitV2Writes(string writeFormat)
    {
        if (string.IsNullOrWhiteSpace(writeFormat) || string.Equals(writeFormat.Trim(), "V3", StringComparison.OrdinalIgnoreCase))
            return false;

        if (string.Equals(writeFormat.Trim(), "V2", StringComparison.OrdinalIgnoreCase))
            return true;

        throw new InvalidOperationException(
            $"Unsupported Security:VariableEncryption:WriteFormat '{writeFormat}'. Supported values are 'V3' (default) and 'V2'.");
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
            var result = _emitV2Writes
                ? EncryptV2(plainText)
                : EncryptV3(plainText, variableSetId);

            // P1-B.5: Debug not Information.
            Log.Debug("Successfully encrypted variable for VariableSet {VariableSetId}", variableSetId);
            return result;
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"Failed to encrypt variable for VariableSet {variableSetId}", ex);
        }
    }

    private string EncryptV2(string plainText)
    {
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

        return $"{EncryptionPrefixV2}{Convert.ToBase64String(envelope)}";
    }

    private string EncryptV3(string plainText, int variableSetId)
    {
        const int saltOffset = 1;
        const int nonceOffset = saltOffset + SaltSizeBytesV3;
        const int tagOffset = nonceOffset + NonceSizeBytes;
        const int ciphertextOffset = tagOffset + TagSizeBytes;

        var plainBytes = Encoding.UTF8.GetBytes(plainText);
        var envelope = new byte[ciphertextOffset + plainBytes.Length];
        envelope[0] = EnvelopeVersionV3;

        var salt = envelope.AsSpan(saltOffset, SaltSizeBytesV3);
        var nonce = envelope.AsSpan(nonceOffset, NonceSizeBytes);
        var tag = envelope.AsSpan(tagOffset, TagSizeBytes);
        var ciphertext = envelope.AsSpan(ciphertextOffset);

        RandomNumberGenerator.Fill(salt);
        RandomNumberGenerator.Fill(nonce);

        Span<byte> associatedData = stackalloc byte[AadPrefixV3.Length + 1 + sizeof(int)];
        WriteAssociatedDataV3(associatedData, EnvelopeVersionV3, variableSetId);

        var derivedKey = DeriveKeyV3(_masterKey, salt, variableSetId);
        try
        {
            using var aes = new AesGcm(derivedKey, TagSizeBytes);
            aes.Encrypt(nonce, plainBytes, ciphertext, tag, associatedData);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plainBytes);
            CryptographicOperations.ZeroMemory(derivedKey);
        }

        return $"{EncryptionPrefixV3}{Convert.ToBase64String(envelope)}";
    }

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
            // P1-B.10: dual-format decrypt. V2 prefix gets the
            // V2 path (random salt from envelope, 600k iters); V1 prefix
            // gets the legacy path (deterministic salt from variableSetId,
            // 10k iters). Existing ciphertexts remain readable.
            string plainText;

            if (encryptedText.StartsWith(EncryptionPrefixV3, StringComparison.Ordinal))
            {
                plainText = DecryptV3(encryptedText, variableSetId);
            }
            else if (encryptedText.StartsWith(EncryptionPrefixV2, StringComparison.Ordinal))
            {
                plainText = DecryptV2(encryptedText);
            }
            else
            {
                // V1 legacy path.
                var base64Data = encryptedText.Substring(_encryptionPrefix.Length);
                var encryptedData = Convert.FromBase64String(base64Data);
                var derivedKey = DeriveKey(_masterKey, variableSetId);
                try
                {
                    plainText = DecryptWithAesGcm(encryptedData, derivedKey);
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(derivedKey);
                }
            }

            Log.Debug("Successfully decrypted variable for VariableSet {VariableSetId}", variableSetId);
            return plainText;
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"Failed to decrypt variable for VariableSet {variableSetId}", ex);
        }
    }

    private string DecryptV3(string encryptedText, int variableSetId)
    {
        var base64Data = encryptedText.Substring(EncryptionPrefixV3.Length);
        var envelope = Convert.FromBase64String(base64Data);

        // V3 layout: version(1) || salt(16) || nonce(12) || tag(16) || ciphertext(var)
        const int saltOffset = 1;
        const int nonceOffset = saltOffset + SaltSizeBytesV3;
        const int tagOffset = nonceOffset + NonceSizeBytes;
        const int ciphertextOffset = tagOffset + TagSizeBytes;

        if (envelope.Length < ciphertextOffset)
            throw new ArgumentException($"V3 envelope too short ({envelope.Length} bytes); expected ≥ {ciphertextOffset}.");

        var version = envelope[0];
        if (version != EnvelopeVersionV3)
            throw new NotSupportedException($"Unsupported V3 envelope version: {version}.");

        var salt = envelope.AsSpan(saltOffset, SaltSizeBytesV3);
        var nonce = envelope.AsSpan(nonceOffset, NonceSizeBytes);
        var tag = envelope.AsSpan(tagOffset, TagSizeBytes);
        var ciphertext = envelope.AsSpan(ciphertextOffset);

        Span<byte> associatedData = stackalloc byte[AadPrefixV3.Length + 1 + sizeof(int)];
        WriteAssociatedDataV3(associatedData, version, variableSetId);

        var derivedKey = DeriveKeyV3(_masterKey, salt, variableSetId);
        try
        {
            var plainBytes = new byte[ciphertext.Length];
            using var aes = new AesGcm(derivedKey, TagSizeBytes);
            try
            {
                aes.Decrypt(nonce, ciphertext, tag, plainBytes, associatedData);
                return Encoding.UTF8.GetString(plainBytes);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plainBytes);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(derivedKey);
        }
    }

    private static void WriteAssociatedDataV3(Span<byte> destination, byte version, int scopeId)
    {
        AadPrefixV3.CopyTo(destination);
        destination[AadPrefixV3.Length] = version;
        BinaryPrimitives.WriteInt32BigEndian(destination[(AadPrefixV3.Length + 1)..], scopeId);
    }

    internal static byte[] DeriveKeyV3(byte[] masterKey, ReadOnlySpan<byte> salt, int scopeId)
    {
        Span<byte> prk = stackalloc byte[DerivedKeySizeBytes];
        Span<byte> info = stackalloc byte[HkdfInfoPrefixV3.Length + sizeof(int)];
        HkdfInfoPrefixV3.CopyTo(info);
        BinaryPrimitives.WriteInt32BigEndian(info[HkdfInfoPrefixV3.Length..], scopeId);

        try
        {
            // RFC 5869 §2.2 HKDF-Extract(salt, IKM) = HMAC-SHA256(salt, IKM).
            // Matches HKDF.DeriveKey bit-for-bit for non-empty keys and remains compatible with empty keys under explicit Warn/Off opt-out.
            HMACSHA256.HashData(salt, masterKey, prk);
            var derivedKey = new byte[DerivedKeySizeBytes];
            HKDF.Expand(HashAlgorithmName.SHA256, prk, derivedKey, info);
            return derivedKey;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(prk);
        }
    }

    private string DecryptV2(string encryptedText)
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

        var derivedKey = DeriveKeyV2(_masterKey, salt);
        try
        {
            var plainBytes = new byte[ciphertext.Length];
            using var aes = new AesGcm(derivedKey, 16);
            try
            {
                aes.Decrypt(nonce, ciphertext, tag, plainBytes);
                return Encoding.UTF8.GetString(plainBytes);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plainBytes);
            }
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
        try
        {
            aes.Encrypt(nonce, plainBytes, ciphertext, tag);
            return (nonce, tag, ciphertext);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plainBytes);
        }
    }

    public Task<List<Variable>> EncryptSensitiveVariablesAsync(
        List<Variable> variables,
        int variableSetId,
        CancellationToken cancellationToken = default)
        => TransformSensitiveVariablesAsync(
            variables,
            value => EncryptAsync(value, variableSetId),
            shouldTransform: value => !string.IsNullOrEmpty(value),
            cancellationToken);

    public Task<List<Variable>> DecryptSensitiveVariablesAsync(
        List<Variable> variables,
        int variableSetId,
        CancellationToken cancellationToken = default)
        => TransformSensitiveVariablesAsync(
            variables,
            value => Decrypt(value, variableSetId),
            shouldTransform: IsValidEncryptedValue,
            cancellationToken);

    private async Task<List<Variable>> TransformSensitiveVariablesAsync(
        List<Variable> variables,
        Func<string, string> transform,
        Func<string, bool> shouldTransform,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (variables == null || variables.Count == 0)
            return [];

        var result = new List<Variable>(variables.Count);
        var workItems = new List<Variable>();

        foreach (var variable in variables)
        {
            var copy = CloneVariable(variable);

            if (copy.IsSensitive && shouldTransform(copy.Value))
                workItems.Add(copy);

            result.Add(copy);
        }

        if (workItems.Count == 0)
            return result;

        var parallelism = ResolveBatchParallelism();
        if (workItems.Count == 1 || parallelism == 1)
        {
            foreach (var variable in workItems)
            {
                cancellationToken.ThrowIfCancellationRequested();
                variable.Value = transform(variable.Value);
            }

            return result;
        }

        var options = new ParallelOptions
        {
            MaxDegreeOfParallelism = parallelism,
            CancellationToken = cancellationToken
        };

        await Parallel.ForEachAsync(workItems, options, (variable, ct) =>
        {
            ct.ThrowIfCancellationRequested();
            variable.Value = transform(variable.Value);
            return ValueTask.CompletedTask;
        }).ConfigureAwait(false);

        return result;
    }

    private int ResolveBatchParallelism()
        => _securitySetting.MaxBatchParallelism is > 0 and var configured
            ? configured
            : Math.Max(1, System.Environment.ProcessorCount);

    internal static Variable CloneVariable(Variable variable) => new()
    {
        Id = variable.Id,
        VariableSetId = variable.VariableSetId,
        Name = variable.Name,
        Description = variable.Description,
        Type = variable.Type,
        IsSensitive = variable.IsSensitive,
        SortOrder = variable.SortOrder,
        CreatedDate = variable.CreatedDate,
        CreatedBy = variable.CreatedBy,
        LastModifiedDate = variable.LastModifiedDate,
        LastModifiedBy = variable.LastModifiedBy,
        PromptLabel = variable.PromptLabel,
        PromptDescription = variable.PromptDescription,
        PromptRequired = variable.PromptRequired,
        Value = variable.Value
    };

    /// <summary>Returns true for random-salt authenticated envelopes (V2 or V3), rejecting legacy V1 and unprefixed plaintext.</summary>
    internal static bool IsModernEnvelope(string encryptedText)
        => !string.IsNullOrEmpty(encryptedText)
            && (encryptedText.StartsWith(EncryptionPrefixV3, StringComparison.Ordinal)
                || encryptedText.StartsWith(EncryptionPrefixV2, StringComparison.Ordinal));

    public bool IsValidEncryptedValue(string encryptedText)
    {
        if (string.IsNullOrEmpty(encryptedText)) return false;

        return IsModernEnvelope(encryptedText)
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
