using Squid.Core.Services.Security;
using Squid.Core.Settings.Security;

namespace Squid.Core.Setup.Secrets;

/// <summary>
/// The at-rest protector for the secrets the server keeps in its own database, built from the configuration alone because it is needed while the host's
/// configuration is still being built, before any container exists. It uses the same master key / key ring and envelope the container's protector uses.
/// Static configuration errors (invalid <c>WriteFormat</c>, <c>ActiveKeyId</c>, <c>Keys</c> IDs, rewrap settings, or malformed keyring entries)
/// fail fast here before <see cref="ServerSecretStore"/> can touch the database.
/// Returns <c>null</c> only when no usable strong active master key is configured (legacy single <c>MasterKey</c> missing/malformed/short/all-zero,
/// or a weak active key under explicit <c>warn</c>/<c>off</c> opt-out), so installs running without at-rest protection keep starting.
/// </summary>
public static class ServerSecretProtection
{
    public static IAtRestSecretProtector TryCreate(IConfiguration configuration)
    {
        var setting = new SecuritySetting(configuration);

        // Fail fast on static configuration typos before ServerSecretStore touches server_secret —
        // swallowing them into null would overwrite an existing sealed secret with plaintext before boot aborts.
        VariableEncryptionStartupCheck.ValidateConfiguration(setting);

        var provider = new ConfigurationMasterKeyProvider(setting);

        if (setting.Keys is { Count: > 0 })
        {
            // Explicit keyring mode: let malformed Base64 in active or retired keys fail fast instead of
            // degrading to protector = null. Only return null if the active key is weak (under warn/off).
            var activeKey = provider.GetActiveKey();
            return activeKey.IsStrongKey
                ? new AtRestSecretProtector(new VariableEncryptionService(setting, provider))
                : null;
        }

        // Legacy single-MasterKey mode: preserve the startup contract where an absent/malformed/short/all-zero
        // MasterKey returns null without throwing.
        try
        {
            var activeKey = provider.GetActiveKey();
            return activeKey.IsStrongKey
                ? new AtRestSecretProtector(new VariableEncryptionService(setting, provider))
                : null;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }
}
