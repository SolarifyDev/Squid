using Squid.Core.Services.Security;
using Squid.Core.Settings.Security;

namespace Squid.Core.Setup.Secrets;

/// <summary>
/// The at-rest protector for the secrets the server keeps in its own database, built from the configuration alone because it is needed while the host's
/// configuration is still being built, before any container exists. It uses the same master key / key ring and envelope the container's protector uses.
/// Null when the install has no usable strong active master key (missing, malformed, short, or all zero): protecting under such a key would only look like
/// protection, and an install that runs without one must keep starting.
/// </summary>
public static class ServerSecretProtection
{
    public static IAtRestSecretProtector TryCreate(IConfiguration configuration)
    {
        var setting = new SecuritySetting(configuration);
        var provider = new ConfigurationMasterKeyProvider(setting);

        try
        {
            var activeKey = provider.GetActiveKey();
            if (!activeKey.IsStrongKey) return null;

            return new AtRestSecretProtector(new VariableEncryptionService(setting, provider));
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }
}
