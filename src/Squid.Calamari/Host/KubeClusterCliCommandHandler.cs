using Squid.Calamari.Kubernetes.Credentials;

namespace Squid.Calamari.Host;

/// <summary>
/// <c>kube-cluster</c>: writes a cloud cluster's kubeconfig to <c>--kubeconfig</c> (owner-only) with its user switched to
/// <c>kube-credential</c>, and prints how the cluster signs users in. When the cluster signs in some way squid-calamari does
/// not, it writes nothing and prints that sign-in, so the kubectl-context script keeps the cloud's CLI. A failure prints
/// one <c>DIAGNOSIS:</c> line on stderr.
/// </summary>
public sealed class KubeClusterCliCommandHandler : ICommandHandler
{
    public const string KubeconfigOption = "--kubeconfig";

    private readonly Lazy<KubeProviderRegistry<IKubeClusterProvider>> _providers;
    private readonly TextWriter _stdout;
    private readonly TextWriter _stderr;
    private readonly Func<IReadOnlyDictionary<string, string>> _environment;

    public KubeClusterCliCommandHandler() : this(KubeCredentialProviders.Clusters(), Console.Out, Console.Error, KubeCredentialRequest.CurrentEnvironment) { }

    internal KubeClusterCliCommandHandler(IEnumerable<IKubeClusterProvider> providers, TextWriter stdout, TextWriter stderr, Func<IReadOnlyDictionary<string, string>> environment)
    {
        // Built on first use: every squid-calamari command creates this handler, only kube commands need the providers.
        _providers = new Lazy<KubeProviderRegistry<IKubeClusterProvider>>(() => new KubeProviderRegistry<IKubeClusterProvider>(providers));
        _stdout = stdout;
        _stderr = stderr;
        _environment = environment;
    }

    public CommandDescriptor Descriptor { get; } = new(
        "kube-cluster",
        "kube-cluster  --provider=<name> --kubeconfig=<path> [provider options]   (azure-aks: --authority-host=<url> --tenant-id=<id> --client-id=<id> --login=spn|workloadidentity --resource-manager=<url> --subscription-id=<id> --resource-group=<name> --cluster-name=<name> --exec-command=<squid-calamari>; gcp-gke: --container-api=<url> --project=<id> --location=<zone or region> --cluster-name=<name> [--internal-ip] --exec-command=<squid-calamari>)",
        "Write a cloud cluster's kubeconfig, its user signing in through kube-credential. Secrets are read from the credential file, never from arguments.");

    public async Task<int> ExecuteAsync(string[] args, CancellationToken ct)
    {
        if (CommandLineArguments.ContainsHelpToken(args))
        {
            UsagePrinter.PrintCommand(Descriptor, _stdout);
            return 0;
        }

        var provider = KubeCredentialRequest.Parse(args, new Dictionary<string, string>()).Option("--provider");

        try
        {
            var request = KubeCredentialRequest.Parse(args, _environment());
            var path = request.Option(KubeconfigOption) is { Length: > 0 } given ? given : throw new KubeCredentialException($"{KubeconfigOption} is required.");
            var cluster = await _providers.Value.Resolve(request.Option("--provider")).GetKubeconfigAsync(request, ct).ConfigureAwait(false);

            if (cluster.Kubeconfig != null) WriteOwnerOnly(path, cluster.Kubeconfig);

            await _stdout.WriteLineAsync(cluster.SignIn).ConfigureAwait(false);

            return 0;
        }
        catch (KubeCredentialException failure)
        {
            await _stderr.WriteLineAsync($"{KubeCredentialCliCommandHandler.DiagnosisPrefix}Squid's {provider} plugin could not get the cluster's kubeconfig: {failure.Message}").ConfigureAwait(false);

            return 1;
        }
    }

    private static void WriteOwnerOnly(string path, string content)
    {
        var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write };

        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

        using (var writer = new StreamWriter(path, new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false), options)) writer.Write(content);

        // An existing file (the script's mktemp) keeps its mode on create; make sure it is owner-only either way.
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }
}
