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
    private const int DefaultMaxBatchParallelism = 4;
    private const int KeyIdSizeBytesV3 = sizeof(int);
    private const int NonceSizeBytes = 12;
    private const int TagSizeBytes = 16;
    private const int DerivedKeySizeBytes = 32;

    private readonly SecuritySetting _securitySetting;
    private readonly IMasterKeyProvider _masterKeyProvider;
    private readonly MasterKeyEntry _activeKey;
    private readonly bool _emitV3Writes;
    private readonly string _encryptionPrefix = "SQUID_ENCRYPTED:";

    /// <summary>
    /// P1-B.10 V2 envelope prefix (random 16-byte salt + 600k PBKDF2-SHA256).
    /// Default write format during the expand/contract rollout; remains readable alongside V1 and V3.
    /// <para>Layout (after the prefix): <c>salt(16) || nonce(12) || tag(16)
    /// || ciphertext(var)</c>, base64-encoded as a whole.</para>
    /// </summary>
    internal const string EncryptionPrefixV2 = "SQUID_ENCRYPTED_V2:";

    /// <summary>
    /// V3 envelope prefix (per-payload random 16-byte salt + HKDF-SHA256 + keyId + purpose/scope-bound AES-256-GCM).
    /// <para>Layout (after the prefix): <c>version(1) || keyId(4 BE) || salt(16) || nonce(12) || tag(16)
    /// || ciphertext(var)</c>, base64-encoded as a whole.</para>
    /// </summary>
    internal const string EncryptionPrefixV3 = "SQUID_ENCRYPTED_V3:";

    internal const byte EnvelopeVersionV3 = 1;
    internal const int SaltSizeBytesV3 = 16;
    internal const int HeaderSizeBytesV3 = 1 + KeyIdSizeBytesV3 + SaltSizeBytesV3 + NonceSizeBytes + TagSizeBytes;
    internal const int MinBase64LengthV3 = ((HeaderSizeBytesV3 + 2) / 3) * 4;

    private static readonly byte[] HkdfInfoPrefixV3 = Encoding.UTF8.GetBytes("Squid.AtRest.AES256GCM.v3\0");
    private static readonly byte[] AadPrefixV3 = Encoding.UTF8.GetBytes("Squid.AtRest.v3\0");

    /// <summary>
    /// PBKDF2-SHA256 iteration count for V2. OWASP 2023 recommendation.
    /// Kept for reading existing V2 ciphertexts, default rollout writes, and weak-key stretching fallback.
    /// </summary>
    internal const int Pbkdf2IterationsV2 = 600_000;

    /// <summary>Per-payload random salt size (V2). 16 bytes is the standard.</summary>
    internal const int SaltSizeBytesV2 = 16;

    public VariableEncryptionService(SecuritySetting securitySetting)
        : this(securitySetting, new ConfigurationMasterKeyProvider(securitySetting))
    {
    }

    public VariableEncryptionService(SecuritySetting securitySetting, IMasterKeyProvider masterKeyProvider)
    {
        _securitySetting = securitySetting ?? throw new ArgumentNullException(nameof(securitySetting));
        _masterKeyProvider = masterKeyProvider ?? throw new ArgumentNullException(nameof(masterKeyProvider));
        VariableEncryptionStartupCheck.ValidateConfiguration(_securitySetting);
        _emitV3Writes = ResolveWriteFormat(_securitySetting.WriteFormat);
        _activeKey = _masterKeyProvider.GetActiveKey();

        if (_emitV3Writes && !_activeKey.IsStrongKey)
        {
            // Weak key under explicit warn/off opt-out: preserve PBKDF2-600k stretching instead of
            // dropping to HKDF-only derivation. Logged once per service instance to avoid per-secret spam.
            Log.Warning(
                "Active MasterKey (keyId={KeyId}) is shorter than {Required} bytes or all-zero; falling back to V2 PBKDF2 writes to preserve key stretching.",
                _activeKey.KeyId, RequiredKeyLengthBytes);
        }
    }

    /// <summary>Returns true when <paramref name="writeFormat"/> opts into V3 writes; false for default V2 writes; throws on unrecognised values.</summary>
    internal static bool ResolveWriteFormat(string writeFormat)
    {
        if (string.IsNullOrWhiteSpace(writeFormat) || string.Equals(writeFormat.Trim(), "V2", StringComparison.OrdinalIgnoreCase))
            return false;

        if (string.Equals(writeFormat.Trim(), "V3", StringComparison.OrdinalIgnoreCase))
            return true;

        throw new InvalidOperationException(
            $"Unsupported Security:VariableEncryption:WriteFormat '{writeFormat}'. Supported values are 'V2' (default) and 'V3'.");
    }

    internal static bool IsStrongMasterKey(byte[] decoded)
        => decoded != null && decoded.Length >= RequiredKeyLengthBytes && !IsAllZero(decoded);

    internal static byte[] DecodeRetiredMasterKey(string? rawBase64, int keyId)
    {
        var settingPath = $"Security:VariableEncryption:Keys:{keyId}";
        if (string.IsNullOrWhiteSpace(rawBase64))
            throw new InvalidOperationException($"Retired master key at {settingPath} is empty.");

        return TryDecodeBase64OrThrow(rawBase64, settingPath);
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
    internal static byte[] ValidateMasterKey(string? rawBase64, EnforcementMode mode, string settingPath = "Security:VariableEncryption:MasterKey")
    {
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

    internal static EnforcementMode ReadEnforcementMode()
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
        => Encrypt(plainText, new EncryptionContext(EncryptionPurposes.Legacy, variableSetId));

    public string Encrypt(string plainText, EncryptionContext context)
    {
        if (string.IsNullOrEmpty(plainText))
            return plainText;

        try
        {
            string result;
            if (_emitV3Writes)
            {
                if (_activeKey.IsStrongKey)
                {
                    result = EncryptV3(plainText, _activeKey, context);
                }
                else
                {
                    // Weak key under explicit warn/off opt-out: preserve PBKDF2-600k stretching instead of
                    // dropping to HKDF-only derivation.
                    result = EncryptV2(plainText, _activeKey.KeyMaterial);
                }
            }
            else
            {
                result = EncryptV2(plainText, _activeKey.KeyMaterial);
            }

            // P1-B.5: Debug not Information.
            Log.Debug("Successfully encrypted variable for VariableSet {VariableSetId}", context.ScopeId);
            return result;
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"Failed to encrypt variable for VariableSet {context.ScopeId}", ex);
        }
    }

    public string EncryptV3(string plainText, EncryptionContext context)
    {
        if (string.IsNullOrEmpty(plainText))
            return plainText;

        if (!_activeKey.IsStrongKey)
            throw new InvalidOperationException("V3 encryption requires a strong active master key (at least 32 non-zero bytes).");

        try
        {
            var result = EncryptV3(plainText, _activeKey, context);
            Log.Debug("Successfully encrypted V3 payload for purpose {Purpose} scope {ScopeId}", context.NormalizedPurpose, context.ScopeId);
            return result;
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"Failed to encrypt V3 payload for scope {context.ScopeId}", ex);
        }
    }

    private static string EncryptV2(string plainText, byte[] masterKey)
    {
        var salt = RandomNumberGenerator.GetBytes(SaltSizeBytesV2);
        var derivedKey = DeriveKeyV2(masterKey, salt);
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

    private static string EncryptV3(string plainText, MasterKeyEntry activeKey, EncryptionContext context)
    {
        const int keyIdOffset = 1;
        const int saltOffset = keyIdOffset + KeyIdSizeBytesV3;
        const int nonceOffset = saltOffset + SaltSizeBytesV3;
        const int tagOffset = nonceOffset + NonceSizeBytes;
        const int ciphertextOffset = tagOffset + TagSizeBytes;

        var plainBytes = Encoding.UTF8.GetBytes(plainText);
        var envelope = new byte[ciphertextOffset + plainBytes.Length];
        envelope[0] = EnvelopeVersionV3;
        BinaryPrimitives.WriteInt32BigEndian(envelope.AsSpan(keyIdOffset, KeyIdSizeBytesV3), activeKey.KeyId);

        var salt = envelope.AsSpan(saltOffset, SaltSizeBytesV3);
        var nonce = envelope.AsSpan(nonceOffset, NonceSizeBytes);
        var tag = envelope.AsSpan(tagOffset, TagSizeBytes);
        var ciphertext = envelope.AsSpan(ciphertextOffset);

        RandomNumberGenerator.Fill(salt);
        RandomNumberGenerator.Fill(nonce);

        var purposeBytes = Encoding.UTF8.GetBytes(context.NormalizedPurpose);
        var associatedData = BuildAssociatedDataV3(EnvelopeVersionV3, activeKey.KeyId, purposeBytes, context.ScopeId);
        var derivedKey = DeriveKeyV3(activeKey.KeyMaterial, salt, purposeBytes, context.ScopeId);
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

    // DecryptAsync's work is entirely synchronous CPU (AES-GCM + KDF — no I/O), so it delegates to
    // this sync core. Callers on a synchronous path (e.g. IEndpointVariableContributor.ContributeVariables)
    // can decrypt without forcing their signatures async. The "Async" name is kept for the existing API.
    public Task<string> DecryptAsync(string encryptedText, int variableSetId)
        => Task.FromResult(Decrypt(encryptedText, variableSetId));

    public Task<string> DecryptAsync(string encryptedText, EncryptionContext context)
        => Task.FromResult(Decrypt(encryptedText, context));

    public string Decrypt(string encryptedText, int variableSetId)
        => Decrypt(encryptedText, new EncryptionContext(EncryptionPurposes.Legacy, variableSetId));

    public string Decrypt(string encryptedText, EncryptionContext context)
    {
        if (string.IsNullOrEmpty(encryptedText) || !IsValidEncryptedValue(encryptedText))
            return encryptedText;

        try
        {
            string plainText;

            if (encryptedText.StartsWith(EncryptionPrefixV3, StringComparison.Ordinal))
            {
                plainText = DecryptV3(encryptedText, context);
            }
            else if (encryptedText.StartsWith(EncryptionPrefixV2, StringComparison.Ordinal))
            {
                plainText = DecryptLegacyWithKeyRing(encryptedText, keyMaterial => DecryptV2(encryptedText, keyMaterial));
            }
            else
            {
                // V1 legacy path: deterministic salt from ScopeId, 10k iterations.
                var base64Data = encryptedText.Substring(_encryptionPrefix.Length);
                var encryptedData = Convert.FromBase64String(base64Data);
                plainText = DecryptLegacyWithKeyRing(encryptedText, keyMaterial => DecryptV1(encryptedData, context.ScopeId, keyMaterial));
            }

            Log.Debug("Successfully decrypted variable for VariableSet {VariableSetId}", context.ScopeId);
            return plainText;
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"Failed to decrypt variable for VariableSet {context.ScopeId}", ex);
        }
    }

    private string DecryptLegacyWithKeyRing(string _, Func<byte[], string> decryptWithKey)
    {
        var keys = _masterKeyProvider.GetAllKeys();
        if (keys.Count == 1)
            return decryptWithKey(keys[0].KeyMaterial);

        CryptographicException lastAuthFailure = null;
        foreach (var entry in keys)
        {
            try
            {
                return decryptWithKey(entry.KeyMaterial);
            }
            catch (CryptographicException ex)
            {
                lastAuthFailure = ex;
            }
        }

        throw lastAuthFailure ?? new CryptographicException("Ciphertext could not be authenticated with any configured master key.");
    }

    private static string DecryptV1(byte[] encryptedData, int variableSetId, byte[] masterKey)
    {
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

    private string DecryptV3(string encryptedText, EncryptionContext context)
    {
        var base64Data = encryptedText.Substring(EncryptionPrefixV3.Length);
        var envelope = Convert.FromBase64String(base64Data);

        // V3 layout: version(1) || keyId(4 BE) || salt(16) || nonce(12) || tag(16) || ciphertext(var)
        const int keyIdOffset = 1;
        const int saltOffset = keyIdOffset + KeyIdSizeBytesV3;
        const int nonceOffset = saltOffset + SaltSizeBytesV3;
        const int tagOffset = nonceOffset + NonceSizeBytes;
        const int ciphertextOffset = tagOffset + TagSizeBytes;

        if (envelope.Length < ciphertextOffset)
            throw new ArgumentException($"V3 envelope too short ({envelope.Length} bytes); expected ≥ {ciphertextOffset}.");

        var version = envelope[0];
        if (version != EnvelopeVersionV3)
            throw new NotSupportedException($"Unsupported V3 envelope version: {version}.");

        var keyId = BinaryPrimitives.ReadInt32BigEndian(envelope.AsSpan(keyIdOffset, KeyIdSizeBytesV3));
        if (keyId < 0)
            throw new ArgumentException($"V3 envelope contains negative key id: {keyId}.");

        var keyEntry = _masterKeyProvider.GetKey(keyId)
            ?? throw new CryptographicException($"Encryption key id {keyId} is not present in the configured key ring.");

        var salt = envelope.AsSpan(saltOffset, SaltSizeBytesV3);
        var nonce = envelope.AsSpan(nonceOffset, NonceSizeBytes);
        var tag = envelope.AsSpan(tagOffset, TagSizeBytes);
        var ciphertext = envelope.AsSpan(ciphertextOffset);

        var purposeBytes = Encoding.UTF8.GetBytes(context.NormalizedPurpose);
        var associatedData = BuildAssociatedDataV3(version, keyId, purposeBytes, context.ScopeId);
        var derivedKey = DeriveKeyV3(keyEntry.KeyMaterial, salt, purposeBytes, context.ScopeId);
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

    internal static byte[] BuildAssociatedDataV3(byte version, int keyId, ReadOnlySpan<byte> purposeBytes, int scopeId)
    {
        if (purposeBytes.Length > ushort.MaxValue)
            throw new ArgumentException("Encryption purpose exceeds maximum supported length.", nameof(purposeBytes));

        var aad = new byte[AadPrefixV3.Length + 1 + KeyIdSizeBytesV3 + sizeof(ushort) + purposeBytes.Length + sizeof(int)];
        var offset = 0;
        AadPrefixV3.CopyTo(aad, offset);
        offset += AadPrefixV3.Length;
        aad[offset++] = version;
        BinaryPrimitives.WriteInt32BigEndian(aad.AsSpan(offset, KeyIdSizeBytesV3), keyId);
        offset += KeyIdSizeBytesV3;
        BinaryPrimitives.WriteUInt16BigEndian(aad.AsSpan(offset, sizeof(ushort)), (ushort)purposeBytes.Length);
        offset += sizeof(ushort);
        purposeBytes.CopyTo(aad.AsSpan(offset));
        offset += purposeBytes.Length;
        BinaryPrimitives.WriteInt32BigEndian(aad.AsSpan(offset, sizeof(int)), scopeId);
        return aad;
    }

    internal static byte[] DeriveKeyV3(byte[] masterKey, ReadOnlySpan<byte> salt, ReadOnlySpan<byte> purposeBytes, int scopeId)
    {
        if (purposeBytes.Length > ushort.MaxValue)
            throw new ArgumentException("Encryption purpose exceeds maximum supported length.", nameof(purposeBytes));

        Span<byte> prk = stackalloc byte[DerivedKeySizeBytes];
        var info = new byte[HkdfInfoPrefixV3.Length + sizeof(ushort) + purposeBytes.Length + sizeof(int)];
        var offset = 0;
        HkdfInfoPrefixV3.CopyTo(info, offset);
        offset += HkdfInfoPrefixV3.Length;
        BinaryPrimitives.WriteUInt16BigEndian(info.AsSpan(offset, sizeof(ushort)), (ushort)purposeBytes.Length);
        offset += sizeof(ushort);
        purposeBytes.CopyTo(info.AsSpan(offset));
        offset += purposeBytes.Length;
        BinaryPrimitives.WriteInt32BigEndian(info.AsSpan(offset, sizeof(int)), scopeId);

        try
        {
            // RFC 5869 §2.2 HKDF-Extract(salt, IKM) = HMAC-SHA256(salt, IKM).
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
            variable => Encrypt(variable.Value, new EncryptionContext(EncryptionPurposes.Variable, variableSetId)),
            shouldTransform: value => !string.IsNullOrEmpty(value),
            cancellationToken);

    public Task<List<Variable>> DecryptSensitiveVariablesAsync(
        List<Variable> variables,
        int variableSetId,
        CancellationToken cancellationToken = default)
        => TransformSensitiveVariablesAsync(
            variables,
            variable => Decrypt(variable.Value, new EncryptionContext(EncryptionPurposes.Variable, variableSetId)),
            shouldTransform: IsValidEncryptedValue,
            cancellationToken);

    public Task<List<Variable>> DecryptSensitiveVariablesAsync(
        List<Variable> variables,
        CancellationToken cancellationToken = default)
        => TransformSensitiveVariablesAsync(
            variables,
            variable => Decrypt(variable.Value, new EncryptionContext(EncryptionPurposes.Variable, variable.VariableSetId)),
            shouldTransform: IsValidEncryptedValue,
            cancellationToken);

    private async Task<List<Variable>> TransformSensitiveVariablesAsync(
        List<Variable> variables,
        Func<Variable, string> transform,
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
                variable.Value = transform(variable);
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
            variable.Value = transform(variable);
            return ValueTask.CompletedTask;
        }).ConfigureAwait(false);

        return result;
    }

    internal int ResolveBatchParallelism()
        => _securitySetting.MaxBatchParallelism is > 0 and var configured
            ? configured
            : Math.Max(1, Math.Min(System.Environment.ProcessorCount, DefaultMaxBatchParallelism));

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

    public bool IsCurrentFormatAndKey(string encryptedText)
    {
        if (string.IsNullOrEmpty(encryptedText)) return false;

        if (!_emitV3Writes || !_activeKey.IsStrongKey)
            return encryptedText.StartsWith(EncryptionPrefixV2, StringComparison.Ordinal);

        return IsCurrentV3Key(encryptedText);
    }

    public bool IsCurrentV3Key(string encryptedText)
    {
        if (string.IsNullOrEmpty(encryptedText) || !_activeKey.IsStrongKey)
            return false;

        if (!encryptedText.StartsWith(EncryptionPrefixV3, StringComparison.Ordinal))
            return false;

        var base64 = encryptedText.AsSpan(EncryptionPrefixV3.Length);
        if (base64.Length < MinBase64LengthV3) return false;

        // Decode only the first 8 base64 chars (6 bytes) to inspect version(1) + keyId(4).
        Span<byte> header = stackalloc byte[6];
        if (!Convert.TryFromBase64Chars(base64[..8], header, out var written) || written < 1 + KeyIdSizeBytesV3)
            return false;

        if (header[0] != EnvelopeVersionV3)
            return false;

        var keyId = BinaryPrimitives.ReadInt32BigEndian(header.Slice(1, KeyIdSizeBytesV3));
        return keyId == _activeKey.KeyId;
    }

    public IReadOnlyList<string> GetCurrentEnvelopeSqlPrefixes()
    {
        if (!_emitV3Writes || !_activeKey.IsStrongKey)
            return [EncryptionPrefixV2];

        return ComputeV3SqlPrefixes(_activeKey.KeyId);
    }

    public IReadOnlyList<string> GetCurrentV3EnvelopeSqlPrefixes()
        => _activeKey.IsStrongKey ? ComputeV3SqlPrefixes(_activeKey.KeyId) : [];

    /// <summary>
    /// Computes the 4 exact 7-character Base64 prefixes for V3 envelopes stamped with <c>(EnvelopeVersionV3, keyId)</c>.
    /// Bytes 0..4 (version + 4-byte big-endian keyId = 40 bits) plus the top 2 bits of salt[0] (4 possible values)
    /// determine the first 7 Base64 characters (42 bits) uniquely with zero false positives and zero false negatives.
    /// </summary>
    internal static IReadOnlyList<string> ComputeV3SqlPrefixes(int keyId)
    {
        Span<byte> header = stackalloc byte[6];
        header[0] = EnvelopeVersionV3;
        BinaryPrimitives.WriteInt32BigEndian(header.Slice(1, KeyIdSizeBytesV3), keyId);

        var prefixes = new string[4];
        for (var i = 0; i < 4; i++)
        {
            header[5] = (byte)(i << 6);
            var encoded = Convert.ToBase64String(header);
            prefixes[i] = string.Concat(EncryptionPrefixV3, encoded.AsSpan(0, 7));
        }

        return prefixes;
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
