using System.Text;

namespace Squid.Calamari.Kubernetes.Credentials;

/// <summary>
/// One <c>kube-credential</c> / <c>kube-diagnose</c> invocation: <see cref="Options"/> are the <c>--name=value</c> arguments
/// in order (a name may repeat, e.g. one <c>--assume-role-arn</c> per role in a chain); <see cref="Environment"/> is the
/// process environment plus the credential file, where the secrets are.
/// </summary>
public sealed class KubeCredentialRequest(IReadOnlyList<KeyValuePair<string, string>> options, IReadOnlyDictionary<string, string> environment)
{
    /// <summary>
    /// A file of <c>NAME=base64(value)</c> lines the kubectl-context script writes (0600, in its scratch or work directory)
    /// and names in the kubeconfig's exec env, so secrets reach the plugin without passing through any process's argv,
    /// the kubeconfig or the environment of kubectl. Its entries override the environment.
    /// </summary>
    public const string CredentialFileVariable = "SQUID_KUBE_CREDENTIAL_FILE";

    public IReadOnlyList<KeyValuePair<string, string>> Options { get; } = options;

    public IReadOnlyDictionary<string, string> Environment { get; } = environment;

    public string Option(string name) => Options.LastOrDefault(o => o.Key == name).Value;

    /// <summary>A variable that is set and not empty, or null.</summary>
    public string Env(string name) => Environment.TryGetValue(name, out var value) && !string.IsNullOrEmpty(value) ? value : null;

    public static KubeCredentialRequest Parse(IEnumerable<string> args, IReadOnlyDictionary<string, string> environment) => new(args.Where(a => a.StartsWith("--", StringComparison.Ordinal)).Select(SplitOption).ToList(), WithCredentialFile(environment));

    public static IReadOnlyDictionary<string, string> CurrentEnvironment() => System.Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>().ToDictionary(e => (string)e.Key, e => (string)e.Value, StringComparer.Ordinal);

    private static IReadOnlyDictionary<string, string> WithCredentialFile(IReadOnlyDictionary<string, string> environment)
    {
        if (!environment.TryGetValue(CredentialFileVariable, out var path) || string.IsNullOrEmpty(path)) return environment;

        var merged = new Dictionary<string, string>(environment, StringComparer.Ordinal);

        foreach (var (name, value) in ReadCredentialFile(path)) merged[name] = value;

        return merged;
    }

    private static IEnumerable<(string Name, string Value)> ReadCredentialFile(string path)
    {
        if (!File.Exists(path))
            throw new KubeCredentialException($"the credential file {path} ({CredentialFileVariable}) does not exist; it lives in the step's work directory, so the kubeconfig cannot be used after the step.");

        foreach (var line in File.ReadAllLines(path).Where(l => l.Contains('=')))
        {
            var separator = line.IndexOf('=', StringComparison.Ordinal);

            yield return (line[..separator], DecodeValue(line[(separator + 1)..], line[..separator], path));
        }
    }

    private static string DecodeValue(string encoded, string name, string path)
    {
        try
        {
            return Encoding.UTF8.GetString(Convert.FromBase64String(encoded.Trim()));
        }
        catch (FormatException)
        {
            throw new KubeCredentialException($"the credential file {path} has a malformed value for {name}.");
        }
    }

    private static KeyValuePair<string, string> SplitOption(string arg)
    {
        var separator = arg.IndexOf('=', StringComparison.Ordinal);

        return separator < 0 ? new(arg, string.Empty) : new(arg[..separator], arg[(separator + 1)..]);
    }
}
