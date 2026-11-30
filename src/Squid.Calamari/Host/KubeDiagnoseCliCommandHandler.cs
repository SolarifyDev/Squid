using Squid.Calamari.Kubernetes.Credentials;

namespace Squid.Calamari.Host;

/// <summary>
/// <c>kube-diagnose</c>: answers one question the kubectl-context script asks the cloud after a cluster rejected the token
/// (e.g. <c>--query=caller-arn</c>). Prints the answer on stdout, or the cloud's error on stderr with a non-zero exit, the
/// way the cloud's own CLI would, so the script's verdicts read the same whichever answered.
/// </summary>
public sealed class KubeDiagnoseCliCommandHandler : ICommandHandler
{
    private readonly Lazy<KubeProviderRegistry<IKubeCredentialDiagnostics>> _providers;
    private readonly TextWriter _stdout;
    private readonly TextWriter _stderr;
    private readonly Func<IReadOnlyDictionary<string, string>> _environment;

    public KubeDiagnoseCliCommandHandler() : this(KubeCredentialProviders.Diagnostics(), Console.Out, Console.Error, KubeCredentialRequest.CurrentEnvironment) { }

    internal KubeDiagnoseCliCommandHandler(IEnumerable<IKubeCredentialDiagnostics> providers, TextWriter stdout, TextWriter stderr, Func<IReadOnlyDictionary<string, string>> environment)
    {
        // Built on first use: every squid-calamari command creates this handler, only kube commands need the providers.
        _providers = new Lazy<KubeProviderRegistry<IKubeCredentialDiagnostics>>(() => new KubeProviderRegistry<IKubeCredentialDiagnostics>(providers));
        _stdout = stdout;
        _stderr = stderr;
        _environment = environment;
    }

    public CommandDescriptor Descriptor { get; } = new(
        "kube-diagnose",
        "kube-diagnose  --provider=<name> --query=<query> [the provider's kube-credential options]   (aws-eks queries: caller-arn, cluster-endpoint, partition-caller-arn)",
        "Ask the cloud a diagnostic question with the credentials kube-credential signs with.");

    public async Task<int> ExecuteAsync(string[] args, CancellationToken ct)
    {
        if (CommandLineArguments.ContainsHelpToken(args))
        {
            UsagePrinter.PrintCommand(Descriptor, _stdout);
            return 0;
        }

        try
        {
            var request = KubeCredentialRequest.Parse(args, _environment());
            var answer = await _providers.Value.Resolve(request.Option("--provider")).QueryAsync(request.Option("--query"), request, ct).ConfigureAwait(false);

            await _stdout.WriteLineAsync(answer).ConfigureAwait(false);

            return 0;
        }
        catch (Exception failure) when (failure is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            await _stderr.WriteLineAsync(failure.Message).ConfigureAwait(false);

            return 1;
        }
    }
}
