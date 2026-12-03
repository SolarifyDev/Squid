using Squid.Core.Services.Security;
using Squid.Core.Settings.PublishedSecrets;

namespace Squid.Core.Setup.Secrets;

/// <summary>
/// Runs once at start, after the schema is migrated and before the host is built. For every registered secret whose configured value is
/// missing or published, returns a per-install replacement kept in the database; the caller layers the result over the configuration so every
/// reader of the setting sees it. A configured value of the install's own is never touched, so its behaviour is byte-identical to before.
/// Development keeps a published value (it still replaces a missing one): local runs and their tokens stay as they are.
/// </summary>
public static class PublishedSecretReplacer
{
    public static IReadOnlyDictionary<string, string> Resolve(IConfiguration configuration, string connectionString, bool isDevelopment)
    {
        var replacements = new Dictionary<string, string>();
        var protector = ServerSecretProtection.TryCreate(configuration);

        foreach (var secret in KnownPublishedSecrets.All)
            AddReplacement(replacements, secret, configuration[secret.SettingPath], connectionString, isDevelopment, protector);

        return replacements;
    }

    private static void AddReplacement(Dictionary<string, string> replacements, PublishedSecret secret, string configured, string connectionString, bool isDevelopment, IAtRestSecretProtector protector)
    {
        if (!secret.NeedsReplacement(configured)) return;

        if (isDevelopment && !string.IsNullOrWhiteSpace(configured))
        {
            Log.Warning("{SettingPath} is the value published in the Squid repository; kept because this is the Development environment", secret.SettingPath);
            return;
        }

        replacements[secret.SettingPath] = ServerSecretStore.GetOrCreate(connectionString, secret.SettingPath, () => RandomSecret.Base64(secret.GeneratedBytes), protector);

        WarnReplaced(secret, configured);
    }

    private static void WarnReplaced(PublishedSecret secret, string configured)
    {
        if (string.IsNullOrWhiteSpace(configured))
        {
            Log.Warning("{SettingPath} is not configured; using a key generated for this install and stored in the database", secret.SettingPath);
            return;
        }

        Log.Warning(
            "{SettingPath} is the value published in the Squid repository, so anyone could forge a sign-in with it. It was replaced with a key generated for " +
            "this install and stored in the database; sign-ins issued with the published value no longer work and users must sign in again. Set the setting " +
            "to your own secret to choose the value yourself", secret.SettingPath);
    }
}
