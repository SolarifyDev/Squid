using Squid.Calamari.Kubernetes.Credentials;

namespace Squid.Calamari.Host;

/// <summary>
/// <c>kube-credential</c>: a client-go exec credential plugin. kubectl runs it (the kubeconfig user's <c>exec</c>), it prints
/// an ExecCredential on stdout. A failure prints one <c>DIAGNOSIS:</c> line on stderr (kubectl passes the plugin's stderr
/// through), so the Squid server reports the cause instead of kubectl's "exec: executable ... failed".
/// </summary>
public sealed class KubeCredentialCliCommandHandler : ICommandHandler
{
    public const string DiagnosisPrefix = "DIAGNOSIS: ";

    private readonly Lazy<KubeProviderRegistry<IKubeCredentialProvider>> _providers;
    private readonly TextWriter _stdout;
    private readonly TextWriter _stderr;
    private readonly Func<IReadOnlyDictionary<string, string>> _environment;

    public KubeCredentialCliCommandHandler() : this(KubeCredentialProviders.Credentials(), Console.Out, Console.Error, KubeCredentialRequest.CurrentEnvironment) { }

    internal KubeCredentialCliCommandHandler(IEnumerable<IKubeCredentialProvider> providers, TextWriter stdout, TextWriter stderr, Func<IReadOnlyDictionary<string, string>> environment)
    {
        // Built on first use: every squid-calamari command creates this handler, only kube commands need the providers.
        _providers = new Lazy<KubeProviderRegistry<IKubeCredentialProvider>>(() => new KubeProviderRegistry<IKubeCredentialProvider>(providers));
        _stdout = stdout;
        _stderr = stderr;
        _environment = environment;
    }

    public CommandDescriptor Descriptor { get; } = new(
        "kube-credential",
        "kube-credential  --provider=<name> [provider options]   (aws-eks: --cluster-name=<name> --region=<region> [--assume-role-arn=<arn> [--assume-role-external-id-env=<variable>] [--assume-role-duration-seconds=<n>]]...; azure-aks: --authority-host=<url> --tenant-id=<id> --client-id=<id> --login=spn|workloadidentity --server-id=<id>; gcp-gke: no options, the service account key comes from the credential file)",
        "Print a Kubernetes ExecCredential (client-go exec plugin). Secrets are read from the environment, never from arguments.");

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
            var credential = await _providers.Value.Resolve(request.Option("--provider")).GetAsync(request, ct).ConfigureAwait(false);

            await _stdout.WriteLineAsync(ExecCredential.Serialize(credential, request.Env(ExecCredential.ExecInfoVariable))).ConfigureAwait(false);

            return 0;
        }
        catch (KubeCredentialException failure)
        {
            await _stderr.WriteLineAsync($"{DiagnosisPrefix}Squid's {provider} credential plugin could not get a Kubernetes token: {failure.Message}").ConfigureAwait(false);

            return 1;
        }
    }
}
