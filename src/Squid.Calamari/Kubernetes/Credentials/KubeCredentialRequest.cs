namespace Squid.Calamari.Kubernetes.Credentials;

/// <summary>
/// One <c>kube-credential</c> / <c>kube-diagnose</c> invocation: <see cref="Options"/> are the <c>--name=value</c> arguments
/// in order (a name may repeat, e.g. one <c>--assume-role-arn</c> per role in a chain); <see cref="Environment"/> is the
/// process environment, where the secrets are.
/// </summary>
public sealed class KubeCredentialRequest(IReadOnlyList<KeyValuePair<string, string>> options, IReadOnlyDictionary<string, string> environment)
{
    public IReadOnlyList<KeyValuePair<string, string>> Options { get; } = options;

    public IReadOnlyDictionary<string, string> Environment { get; } = environment;

    public string Option(string name) => Options.LastOrDefault(o => o.Key == name).Value;

    /// <summary>A variable that is set and not empty, or null.</summary>
    public string Env(string name) => Environment.TryGetValue(name, out var value) && !string.IsNullOrEmpty(value) ? value : null;

    public static KubeCredentialRequest Parse(IEnumerable<string> args, IReadOnlyDictionary<string, string> environment) => new(args.Where(a => a.StartsWith("--", StringComparison.Ordinal)).Select(SplitOption).ToList(), environment);

    public static IReadOnlyDictionary<string, string> CurrentEnvironment() => System.Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>().ToDictionary(e => (string)e.Key, e => (string)e.Value, StringComparer.Ordinal);

    private static KeyValuePair<string, string> SplitOption(string arg)
    {
        var separator = arg.IndexOf('=', StringComparison.Ordinal);

        return separator < 0 ? new(arg, string.Empty) : new(arg[..separator], arg[(separator + 1)..]);
    }
}
