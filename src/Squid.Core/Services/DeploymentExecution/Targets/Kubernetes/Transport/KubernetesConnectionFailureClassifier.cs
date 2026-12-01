namespace Squid.Core.Services.DeploymentExecution.Kubernetes;

/// <summary>
/// Turns kubectl / kubectl-context output into a plain-language cause, so an operator reads
/// WHY a cluster connection failed before the raw output. Rules are ordered from most to least
/// specific: e.g. a proxy failure also contains "no such host", and an anonymous request is
/// also a 403. Returns null when no rule matches.
/// </summary>
public static class KubernetesConnectionFailureClassifier
{
    // Prefix of every input-validation failure the kubectl-context scripts print.
    public const string ScriptErrorMarker = "ERROR: Cannot connect to Kubernetes target";

    // Prefix of a verdict the kubectl-context script reached by asking the cloud provider why the
    // cluster rejected it (e.g. the AWS diagnostics); more specific than any kubectl message.
    public const string DiagnosisMarker = "DIAGNOSIS: ";

    public const string CredentialPluginMissing = "A credential tool kubectl needs is not installed on the Squid server ({0}). Install it on the server, or use an account type that does not need it.";
    public const string ProxyFailed = "The configured proxy refused or could not forward the connection. Check the proxy host, port and credentials on the target.";
    public const string TlsFailed = "TLS verification failed: the cluster's certificate is not trusted. Select the cluster's CA certificate on the target, or enable 'Skip TLS verification' only for testing.";
    public const string Anonymous = "The cluster received no usable credentials and treated Squid as an anonymous user (system:anonymous). Select an account, client certificate or Pod Service Account on the target.";
    public const string Unauthorized = "Authentication failed (401 Unauthorized): the cluster did not accept the credentials Squid sent. The token, certificate or cloud identity is wrong, expired, or not known to this cluster.";
    public const string Forbidden = "Authenticated, but not authorized (403 Forbidden): the identity is valid but RBAC does not allow this request. Bind the identity to a Role or ClusterRole that grants the access deployments need.";
    public const string DnsFailed = "The Cluster URL's host name could not be resolved (DNS). Check the Cluster URL on the target and that the Squid server can resolve it.";
    public const string ConnectionRefused = "The connection was refused: nothing is listening at the Cluster URL. Check the host and port of the Cluster URL.";
    public const string TimedOut = "Timed out connecting to the cluster: the Cluster URL is not reachable from the Squid server (firewall, security group, private endpoint or wrong address).";

    private static readonly (string[] Markers, string Cause)[] Rules =
    {
        (new[] { "proxyconnect", "Proxy Authentication Required" }, ProxyFailed),
        (new[] { "x509:", "certificate signed by unknown authority", "tls: failed to verify", "certificate is valid for" }, TlsFailed),
        (new[] { "system:anonymous", "Please enter Username" }, Anonymous),
        (new[] { "You must be logged in to the server", "(Unauthorized)" }, Unauthorized),
        (new[] { "(Forbidden)", " is forbidden:" }, Forbidden),
        (new[] { "no such host", "server misbehaving" }, DnsFailed),
        (new[] { "connection refused", "was refused - did you specify the right host or port" }, ConnectionRefused),
        (new[] { "i/o timeout", "context deadline exceeded", "Client.Timeout exceeded", "TLS handshake timeout" }, TimedOut)
    };

    public static string Classify(IEnumerable<string> outputLines)
    {
        var lines = outputLines?.Where(l => !string.IsNullOrWhiteSpace(l)).ToList() ?? new List<string>();

        return FindDiagnosis(lines) ?? FindScriptError(lines) ?? FindMissingCredentialPlugin(lines) ?? FindRuleCause(lines);
    }

    private static string FindDiagnosis(List<string> lines)
    {
        var line = lines.FirstOrDefault(l => l.StartsWith(DiagnosisMarker, StringComparison.Ordinal));

        return line?[DiagnosisMarker.Length..].Trim();
    }

    private static string FindScriptError(List<string> lines)
    {
        var line = lines.FirstOrDefault(l => l.Contains(ScriptErrorMarker, StringComparison.Ordinal));

        return line?[(line.IndexOf(ScriptErrorMarker, StringComparison.Ordinal) + "ERROR: ".Length)..].Trim();
    }

    private static string FindMissingCredentialPlugin(List<string> lines)
    {
        var line = lines.FirstOrDefault(l => l.Contains("executable file not found", StringComparison.Ordinal) || l.Contains("getting credentials: exec:", StringComparison.Ordinal));

        return line == null ? null : string.Format(CredentialPluginMissing, line.Trim());
    }

    private static string FindRuleCause(List<string> lines)
    {
        foreach (var (markers, cause) in Rules)
            if (lines.Any(l => markers.Any(m => l.Contains(m, StringComparison.OrdinalIgnoreCase)))) return cause;

        return null;
    }
}
