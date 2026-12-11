using Squid.Core.Settings.Security;
using Squid.Message.Hardening;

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
                if (!int.TryParse(rawId, out var keyId) || keyId < 0)
                    throw new InvalidOperationException($"Invalid key id '{rawId}' in Security:VariableEncryption:Keys. Key IDs must be non-negative integers.");

                rawKeys[keyId] = encoded;
            }
        }

        // Single-key backward compatibility: MasterKey maps to keyId 0 when not explicitly overridden in Keys.
        if (!rawKeys.ContainsKey(0) && (rawKeys.Count == 0 || !string.IsNullOrWhiteSpace(_setting.MasterKey)))
            rawKeys[0] = _setting.MasterKey;

        if (!rawKeys.TryGetValue(activeKeyId, out var activeRawKey))
            throw new InvalidOperationException($"Security:VariableEncryption:ActiveKeyId '{activeKeyId}' does not match any configured key.");

        var activeBytes = VariableEncryptionService.ValidateMasterKey(activeRawKey, enforcementMode);
        var activeEntry = new MasterKeyEntry(activeKeyId, activeBytes, VariableEncryptionService.IsStrongMasterKey(activeBytes));

        var byId = new Dictionary<int, MasterKeyEntry> { [activeKeyId] = activeEntry };
        var ordered = new List<MasterKeyEntry> { activeEntry };

        foreach (var (keyId, rawKey) in rawKeys.OrderByDescending(kv => kv.Key))
        {
            if (keyId == activeKeyId) continue;

            var bytes = VariableEncryptionService.ValidateMasterKey(rawKey, enforcementMode);
            var entry = new MasterKeyEntry(keyId, bytes, VariableEncryptionService.IsStrongMasterKey(bytes));
            byId[keyId] = entry;
            ordered.Add(entry);
        }

        return new KeyRing(activeEntry, byId, ordered);
    }

    private sealed record KeyRing(MasterKeyEntry Active, Dictionary<int, MasterKeyEntry> ById, List<MasterKeyEntry> Ordered);
}
