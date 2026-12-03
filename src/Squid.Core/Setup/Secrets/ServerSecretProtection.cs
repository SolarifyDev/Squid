using Squid.Core.Services.Security;
using Squid.Core.Settings.Security;
using Squid.Message.Hardening;

namespace Squid.Core.Setup.Secrets;

/// <summary>
/// The at-rest protector for the secrets the server keeps in its own database, built from the configuration alone because it is needed while the host's
/// configuration is still being built, before any container exists. It is the same master key and envelope the container's protector uses.
/// Null when the install has no usable master key (missing, malformed, short or all zero): protecting under such a key would only look like protection,
/// and an install that runs without one must keep starting.
/// </summary>
public static class ServerSecretProtection
{
    public static IAtRestSecretProtector TryCreate(IConfiguration configuration)
    {
        var setting = new SecuritySetting(configuration);

        if (!HasUsableMasterKey(setting.MasterKey)) return null;

        return new AtRestSecretProtector(new VariableEncryptionService(setting));
    }

    private static bool HasUsableMasterKey(string masterKey)
    {
        try
        {
            VariableEncryptionService.ValidateMasterKey(masterKey, EnforcementMode.Strict);

            return true;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }
}
