namespace Squid.Core.Settings.Scripts;

/// <summary>
/// What a script that runs on the server (a KubernetesApi target, any server-local transport) does NOT inherit from the server's environment.
/// A script inherits everything the server has except Squid's own secrets (<see cref="ScriptEnvironmentDenylist"/>, fixed in code), so a variable an operator set for their scripts keeps working.
/// An operator may hide more in the <c>ScriptEnvironment</c> configuration section; there is no way to let a Squid secret through.
/// </summary>
public class ScriptEnvironmentSetting : IConfigurationSetting
{
    public const string SectionName = "ScriptEnvironment";

    public ScriptEnvironmentSetting() { }

    public ScriptEnvironmentSetting(IConfiguration configuration)
    {
        var section = configuration.GetSection(SectionName);

        AdditionalDeniedNames = section.GetSection(nameof(AdditionalDeniedNames)).Get<string[]>() ?? Array.Empty<string>();
        AdditionalDeniedPrefixes = section.GetSection(nameof(AdditionalDeniedPrefixes)).Get<string[]>() ?? Array.Empty<string>();
    }

    /// <summary>Extra exact names (case-insensitive) a script must not inherit.</summary>
    public string[] AdditionalDeniedNames { get; set; } = Array.Empty<string>();

    /// <summary>Extra name prefixes (case-insensitive) a script must not inherit.</summary>
    public string[] AdditionalDeniedPrefixes { get; set; } = Array.Empty<string>();
}
