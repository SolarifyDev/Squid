using System.Collections;
using Squid.Core.Settings.Scripts;

namespace Squid.Core.Services.DeploymentExecution.Infrastructure;

/// <summary>
/// Decides which of the server's environment variables a server-local script inherits: all of them, except Squid's own secrets (<see cref="ScriptEnvironmentDenylist"/>)
/// and what the operator chose to hide. The one place this is decided, so every server-side process launch applies the same rule.
/// </summary>
public sealed class ScriptEnvironmentPolicy
{
    private readonly HashSet<string> _deniedNames;
    private readonly string[] _deniedPrefixes;

    public ScriptEnvironmentPolicy(ScriptEnvironmentSetting setting = null)
    {
        setting ??= new ScriptEnvironmentSetting();

        _deniedNames = new HashSet<string>(Clean(setting.AdditionalDeniedNames), StringComparer.OrdinalIgnoreCase);
        _deniedPrefixes = Clean(setting.AdditionalDeniedPrefixes).ToArray();
    }

    public bool IsInheritable(string name)
    {
        if (string.IsNullOrEmpty(name)) return false;
        if (ScriptEnvironmentDenylist.IsDenied(name)) return false;

        return !_deniedNames.Contains(name) && !_deniedPrefixes.Any(p => name.StartsWith(p, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The child's environment: the inheritable part of <paramref name="inherited"/>, then <paramref name="explicitVariables"/> (the caller's own, never filtered).</summary>
    public Dictionary<string, string> Build(IEnumerable<KeyValuePair<string, string>> inherited, Dictionary<string, string> explicitVariables)
    {
        var environment = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var (name, value) in inherited)
        {
            if (IsInheritable(name)) environment[name] = value;
        }

        if (explicitVariables == null) return environment;

        foreach (var (name, value) in explicitVariables)
            environment[name] = value;

        return environment;
    }

    /// <summary>Names (never values) of <paramref name="inherited"/> that a script does not get.</summary>
    public List<string> DroppedNames(IEnumerable<KeyValuePair<string, string>> inherited)
    {
        return inherited.Select(e => e.Key).Where(n => !IsInheritable(n)).OrderBy(n => n, StringComparer.Ordinal).ToList();
    }

    public static IEnumerable<KeyValuePair<string, string>> CurrentProcessEnvironment()
    {
        foreach (DictionaryEntry entry in Environment.GetEnvironmentVariables())
            yield return new KeyValuePair<string, string>((string)entry.Key, (string)entry.Value ?? string.Empty);
    }

    private static IEnumerable<string> Clean(string[] values) => (values ?? Array.Empty<string>()).Where(v => !string.IsNullOrWhiteSpace(v)).Select(v => v.Trim());
}
