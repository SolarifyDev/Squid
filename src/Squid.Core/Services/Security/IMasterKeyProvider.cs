using Squid.Core.Settings.Security;

namespace Squid.Core.Services.Security;

/// <summary>A single validated master key entry in the server's key ring.</summary>
public sealed class MasterKeyEntry(int keyId, byte[] keyMaterial, bool isStrongKey)
{
    public int KeyId { get; } = keyId;

    public byte[] KeyMaterial { get; } = keyMaterial;

    /// <summary>True when key material is ≥ 32 bytes and not all-zero (eligible for HKDF-only V3 writes).</summary>
    public bool IsStrongKey { get; } = isStrongKey;
}

/// <summary>
/// Provides the active encryption master key and read-only retired keys by <c>keyId</c>.
/// This seam lets future deployments back key material with AWS KMS, Azure Key Vault, or HashiCorp Vault
/// without changing the V3 envelope format.
/// </summary>
public interface IMasterKeyProvider : IScopedDependency
{
    MasterKeyEntry GetActiveKey();

    MasterKeyEntry GetKey(int keyId);

    IReadOnlyList<MasterKeyEntry> GetAllKeys();
}

public sealed class ConfigurationMasterKeyProvider : IMasterKeyProvider
{
    private readonly SecuritySetting _setting;
    private readonly Lazy<KeyRing> _ring;

    public ConfigurationMasterKeyProvider(SecuritySetting setting)
    {
        _setting = setting ?? throw new ArgumentNullException(nameof(setting));
        _ring = new Lazy<KeyRing>(BuildKeyRing, LazyThreadSafetyMode.ExecutionAndPublication);
    }

    public MasterKeyEntry GetActiveKey() => _ring.Value.Active;

    public MasterKeyEntry GetKey(int keyId) => _ring.Value.ById.TryGetValue(keyId, out var entry) ? entry : null;

    public IReadOnlyList<MasterKeyEntry> GetAllKeys() => _ring.Value.Ordered;

    private KeyRing BuildKeyRing()
    {
        VariableEncryptionStartupCheck.ValidateConfiguration(_setting);

        var enforcementMode = VariableEncryptionService.ReadEnforcementMode();
        var activeKeyId = _setting.ActiveKeyId ?? 0;
        var configuredKeys = _setting.Keys;

        var rawKeys = new Dictionary<int, string>();
        if (configuredKeys is { Count: > 0 })
        {
            foreach (var (rawId, encoded) in configuredKeys)
            {
                var keyId = VariableEncryptionStartupCheck.ParseCanonicalKeyId(rawId);
                if (!rawKeys.TryAdd(keyId, encoded))
                    throw new InvalidOperationException($"Security:VariableEncryption:Keys contains duplicate key id '{keyId}'.");
            }
        }
        else
        {
            // Single-key backward compatibility: when Keys is not configured, MasterKey maps to keyId 0.
            // When Keys IS configured, Keys is authoritative so a stale MasterKey in an inherited config
            // layer cannot silently resurrect a retired keyId 0.
            rawKeys[0] = _setting.MasterKey;
        }

        if (!rawKeys.TryGetValue(activeKeyId, out var activeRawKey))
            throw new InvalidOperationException($"Security:VariableEncryption:ActiveKeyId '{activeKeyId}' does not match any configured key.");

        var activeSettingPath = configuredKeys is { Count: > 0 }
            ? $"Security:VariableEncryption:Keys:{activeKeyId}"
            : "Security:VariableEncryption:MasterKey";
        var activeBytes = VariableEncryptionService.ValidateMasterKey(activeRawKey, enforcementMode, activeSettingPath);
        var activeEntry = new MasterKeyEntry(activeKeyId, activeBytes, VariableEncryptionService.IsStrongMasterKey(activeBytes));

        var byId = new Dictionary<int, MasterKeyEntry> { [activeKeyId] = activeEntry };
        var ordered = new List<MasterKeyEntry> { activeEntry };

        foreach (var (keyId, rawKey) in rawKeys.OrderByDescending(kv => kv.Key))
        {
            if (keyId == activeKeyId) continue;

            // Retired keys are read-only for decrypting historical data; allow rotating off a legacy weak key
            // even under Strict enforcement while still rejecting empty or malformed base64.
            var bytes = VariableEncryptionService.DecodeRetiredMasterKey(rawKey, keyId);
            var entry = new MasterKeyEntry(keyId, bytes, VariableEncryptionService.IsStrongMasterKey(bytes));
            byId[keyId] = entry;
            ordered.Add(entry);
        }

        return new KeyRing(activeEntry, byId, ordered);
    }

    private sealed record KeyRing(MasterKeyEntry Active, Dictionary<int, MasterKeyEntry> ById, List<MasterKeyEntry> Ordered);
}
