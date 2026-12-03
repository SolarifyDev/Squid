namespace Squid.Core.Settings.Scripts;

/// <summary>
/// The server's own secrets, by the configuration keys Squid reads them from (an environment variable <c>A__B</c> is the key <c>A:B</c>). A script never inherits one.
/// Only Squid's keys are listed, never a guess at what an operator names a variable, so whatever an operator set for their scripts keeps working.
/// <see cref="SecretSettings"/> is the ledger a test holds every setting class to: a setting that carries a secret must be listed here.
/// </summary>
public static class ScriptEnvironmentDenylist
{
    /// <summary>Setting class name -> the configuration key (a section or one key) its secret is read from.</summary>
    public static readonly IReadOnlyDictionary<string, string> SecretSettings = new Dictionary<string, string>
    {
        ["SquidConnectionString"] = "SquidStore",
        ["SecuritySetting"] = "Security",
        ["SelfCertSetting"] = "SelfCert",
        ["JwtSymmetricKeySetting"] = "Authentication",
        ["WiltechsAuthenticationSettings"] = "Authentication",
        ["RedisCacheConnectionStringSetting"] = "RedisCacheConnectionString",
        ["EmbeddedServicesSetting"] = "EmbeddedServices",
        ["BootstrapAdminSetting"] = "Bootstrap",
        ["SetupAdminSetting"] = "Setup",
        ["SerilogApiKeySetting"] = "Serilog:Seq:ApiKey"
    };

    /// <summary>Configuration keys with a secret under them that no setting class reads by that name (the ASP.NET connection-string section, the Redis section).</summary>
    public static readonly string[] OtherKeys = { "ConnectionStrings", "Redis" };

    /// <summary>The names the container entrypoint and the Helm chart set the secrets by, before they are mapped to a configuration key.</summary>
    public static readonly string[] LaunchNames = { "SQUID_DB", "SQUID_REDIS" };

    public static readonly string[] LaunchPrefixes = { "SQUID_ADMIN_" };

    public static IEnumerable<string> Keys => SecretSettings.Values.Concat(OtherKeys).Distinct(StringComparer.OrdinalIgnoreCase);

    public static bool IsDenied(string name)
    {
        if (LaunchNames.Any(n => string.Equals(n, name, StringComparison.OrdinalIgnoreCase))) return true;
        if (LaunchPrefixes.Any(p => name.StartsWith(p, StringComparison.OrdinalIgnoreCase))) return true;

        var key = name.Replace("__", ":", StringComparison.Ordinal);

        return Keys.Any(k => key.Equals(k, StringComparison.OrdinalIgnoreCase) || key.StartsWith(k + ":", StringComparison.OrdinalIgnoreCase));
    }
}
