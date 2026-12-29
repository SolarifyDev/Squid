using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Deployments.Account;
using Squid.Core.Services.DeploymentExecution;
using Squid.Core.Services.DeploymentExecution.Infrastructure;
using Squid.Core.Services.DeploymentExecution.Intents;
using Squid.Core.Services.DeploymentExecution.Kubernetes;
using Squid.Core.Services.DeploymentExecution.Kubernetes.Rendering;
using Squid.Core.Services.DeploymentExecution.Lifecycle;
using Squid.Core.Services.DeploymentExecution.Packages;
using Squid.Core.Services.DeploymentExecution.Rendering;
using Squid.Core.Services.DeploymentExecution.Script;
using Squid.Core.Services.DeploymentExecution.Script.Files;
using Squid.Core.Services.DeploymentExecution.Transport;
using Squid.Core.Services.DeploymentExecution.Variables;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Account;
using Squid.Message.Models.Deployments.Execution;
using Squid.Message.Models.Deployments.Machine;
using Squid.Message.Models.Deployments.Process;
using Squid.Message.Models.Deployments.Variable;

namespace Squid.UnitTests.Services.Deployments.Kubernetes;

/// <summary>
/// Seam tests for the KubernetesApi deploy path: the REAL <see cref="KubernetesApiIntentRenderer"/>
/// feeds the REAL <see cref="LocalProcessExecutionStrategy"/> wired with the REAL
/// <see cref="KubernetesApiScriptContextPreparer"/> — the exact composition
/// <see cref="KubernetesApiTransport"/> gets from DI. The kubectl context must be applied exactly
/// once. A second copy re-exports the static AWS keys over an assumed role's session (every AWS
/// role deploy fails while health checks stay green) and re-arms the bash EXIT trap / reassigns the
/// PowerShell cleanup paths, so the first copy's kubeconfig and credential files leak into /tmp.
/// </summary>
[Collection(Squid.UnitTests.Support.KubectlContextScriptCollection.Name)]
public class KubernetesApiContextWrappedOnceTests
{
    // First line of the context preamble in both KubectlContext.sh and KubectlContext.ps1.
    private const string PreambleMarker = "# --- Configure kubectl context ---";

    public static TheoryData<string, ScriptSyntax> DeployIntents() => new()
    {
        { "RunScript", ScriptSyntax.Bash },
        { "RunScript", ScriptSyntax.PowerShell },
        { "KubernetesApply", ScriptSyntax.Bash },
        { "KubernetesApply", ScriptSyntax.PowerShell },
        { "HelmUpgrade", ScriptSyntax.Bash },
        { "HelmUpgrade", ScriptSyntax.PowerShell },
        { "Kustomize", ScriptSyntax.Bash },
        { "Kustomize", ScriptSyntax.PowerShell }
    };

    [Theory]
    [MemberData(nameof(DeployIntents))]
    public async Task Deploy_RenderedIntent_ExecutedScriptCarriesContextPreambleOnce(string intentKind, ScriptSyntax syntax)
    {
        var runner = new ScriptCapturingRunner();
        var context = NewRenderContext(TokenEndpoint(), new List<VariableDto>());

        var request = await RenderAsync(NewIntent(intentKind, syntax), context).ConfigureAwait(false);

        await NewStrategy(runner).ExecuteScriptAsync(request, CancellationToken.None).ConfigureAwait(false);

        CountOccurrences(runner.ExecutedScript, PreambleMarker).ShouldBe(1, $"{intentKind}/{syntax}: the kubectl context must be applied exactly once between the renderer and the execution strategy");
        runner.ExecutedScript.ShouldContain(UserMarker(intentKind));
    }

    [Theory]
    [InlineData(ScriptSyntax.Bash)]
    [InlineData(ScriptSyntax.PowerShell)]
    public async Task HealthCheckStyle_UnwrappedApplyRequest_StrategyAddsContextPreambleOnce(ScriptSyntax syntax)
    {
        var runner = new ScriptCapturingRunner();

        var request = new ScriptExecutionRequest
        {
            ScriptBody = "echo health-probe",
            Syntax = syntax,
            ExecutionMode = ExecutionMode.DirectScript,
            ContextPreparationPolicy = ContextPreparationPolicy.Apply,
            EndpointContext = TokenEndpoint(),
            Variables = new List<VariableDto>()
        };

        await NewStrategy(runner).ExecuteScriptAsync(request, CancellationToken.None).ConfigureAwait(false);

        CountOccurrences(runner.ExecutedScript, PreambleMarker).ShouldBe(1, "a request nobody wrapped yet (TargetScriptRunner / health check) must still get the kubectl context from the strategy");
    }

    // ClientCertificate: kubeconfig + client cert + client key (paths seen by the kubectl shim).
    // Token: kubeconfig (seen by the shim) + the cred-token file holding the secret: a new /tmp/cred-* file counts as this deploy's only when it holds
    // this run's unique token, because the script writes every cred file to the shared /tmp and another process's in-flight file must not be blamed here.
    [Theory]
    [InlineData(AccountType.ClientCertificate, 3)]
    [InlineData(AccountType.Token, 1)]
    public async Task Deploy_RealBash_RemovesEveryKubeconfigAndCredentialFileItCreated(AccountType accountType, int minimumPathsSeenByKubectl)
    {
        if (OperatingSystem.IsWindows()) return;

        using var shims = new ShimDirectory();

        var result = await RunRealDeployAsync(shims, CredentialEndpoint(accountType, shims.Secret)).ConfigureAwait(false);

        result.Success.ShouldBeTrue($"deploy script failed: {string.Join('\n', result.LogLines)}");
        shims.RecordedTempPaths().Count.ShouldBeGreaterThanOrEqualTo(minimumPathsSeenByKubectl, "the kubectl shim must have seen the context's temp paths — otherwise this test proves nothing");

        shims.CreatedTempPaths().Where(File.Exists).ShouldBeEmpty("kubeconfig / credential temp files of this deploy were left behind in /tmp");
    }

    [Theory]
    [InlineData(AccountType.AmazonWebServicesRoleAccount, false)]
    [InlineData(AccountType.AmazonWebServicesAccount, true)]
    public async Task Deploy_RealBash_AwsAssumedRole_Succeeds(AccountType accountType, bool endpointLevelRole)
    {
        if (OperatingSystem.IsWindows()) return;

        using var shims = new ShimDirectory();

        var result = await RunRealDeployAsync(shims, AwsEndpoint(accountType, endpointLevelRole)).ConfigureAwait(false);

        result.Success.ShouldBeTrue($"AWS role deploy failed — a second context copy calls `aws sts assume-role` with static keys plus the first copy's AWS_SESSION_TOKEN:\n{string.Join('\n', result.LogLines)}");
        result.LogLines.ShouldContain("user-script-ran");
    }

    // ── Pipeline under test ─────────────────────────────────────────────────

    private static async Task<ScriptExecutionResult> RunRealDeployAsync(ShimDirectory shims, EndpointContext endpoint)
    {
        var runner = new PathPrependingRunner(new LocalProcessRunner(), shims.Path);
        var context = NewRenderContext(endpoint, new List<VariableDto>());

        var request = await RenderAsync(NewIntent("RunScript", ScriptSyntax.Bash, "echo user-script-ran"), context).ConfigureAwait(false);
        request.Timeout = TimeSpan.FromMinutes(1);

        return await NewStrategy(runner).ExecuteScriptAsync(request, CancellationToken.None).WaitAsync(TimeSpan.FromMinutes(2)).ConfigureAwait(false);
    }

    private static Task<ScriptExecutionRequest> RenderAsync(ExecutionIntent intent, IntentRenderContext context)
    {
        var renderer = new KubernetesApiIntentRenderer(new KubernetesApiContextScriptBuilder());

        return renderer.RenderAsync(intent, context, CancellationToken.None);
    }

    // Same composition KubernetesApiTransport receives from DI.
    private static LocalProcessExecutionStrategy NewStrategy(ILocalProcessRunner runner)
    {
        var preparer = new KubernetesApiScriptContextPreparer(new KubernetesApiContextScriptBuilder(), runner);

        return new LocalProcessExecutionStrategy(new Mock<ICalamariPayloadBuilder>().Object, runner, preparer);
    }

    // ── Intents ─────────────────────────────────────────────────────────────

    private static ExecutionIntent NewIntent(string kind, ScriptSyntax syntax, string scriptBody = "echo user-marker") => kind switch
    {
        "RunScript" => new RunScriptIntent { Name = "run-script", StepName = "s", ActionName = "a", ScriptBody = scriptBody, Syntax = syntax },
        "KubernetesApply" => new KubernetesApplyIntent { Name = "k8s-apply", StepName = "s", ActionName = "a", YamlFiles = new[] { DeploymentFile.Asset("deploy.yaml", new byte[] { 0x41 }) }, Namespace = "default", Syntax = syntax, FieldManager = "squid-deploy", StatusCheckTimeoutSeconds = 300 },
        "HelmUpgrade" => new HelmUpgradeIntent { Name = "helm-upgrade", StepName = "s", ActionName = "a", Syntax = syntax, ReleaseName = "user-marker-release", ChartReference = "my-chart" },
        "Kustomize" => new KubernetesKustomizeIntent { Name = "k8s-kustomize-apply", StepName = "s", ActionName = "a", Syntax = syntax, OverlayPath = "user-marker-overlay" },
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    private static string UserMarker(string kind) => kind switch
    {
        "RunScript" => "echo user-marker",
        "KubernetesApply" => "deploy.yaml",
        "HelmUpgrade" => "user-marker-release",
        "Kustomize" => "user-marker-overlay",
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    private static IntentRenderContext NewRenderContext(EndpointContext endpoint, List<VariableDto> variables)
    {
        return new IntentRenderContext
        {
            Target = new DeploymentTargetContext { Machine = new Machine { Id = 1, Name = "m1" }, CommunicationStyle = CommunicationStyle.KubernetesApi, EndpointContext = endpoint },
            Step = new DeploymentStepDto { Name = "s" },
            EffectiveVariables = variables,
            VariableDictionary = VariableDictionaryFactory.Create(variables),
            ServerTaskId = 1,
            ReleaseVersion = "1.0.0",
            PackageReferences = new List<PackageAcquisitionResult>()
        };
    }

    // ── Endpoints ───────────────────────────────────────────────────────────

    private static EndpointContext TokenEndpoint()
    {
        var endpoint = NewEndpoint(KubernetesApiEndpointProviderType.None, null);
        endpoint.SetAccountData(AccountType.Token, DeploymentAccountCredentialsConverter.Serialize(new TokenCredentials { Token = "tok" }));

        return endpoint;
    }

    private static EndpointContext CredentialEndpoint(AccountType accountType, string secret)
    {
        var endpoint = NewEndpoint(KubernetesApiEndpointProviderType.None, null);

        object credentials = accountType == AccountType.ClientCertificate
            ? new ClientCertificateCredentials { ClientCertificateData = "client-cert", ClientCertificateKeyData = "client-key" }
            : new TokenCredentials { Token = secret };

        endpoint.SetAccountData(accountType, DeploymentAccountCredentialsConverter.Serialize(credentials));

        return endpoint;
    }

    private static EndpointContext AwsEndpoint(AccountType accountType, bool endpointLevelRole)
    {
        var eks = new KubernetesApiAwsEksConfig { ClusterName = "c1", Region = "us-east-1", AssumeRoleArn = endpointLevelRole ? "arn:aws:iam::1:role/endpoint" : null };
        var endpoint = NewEndpoint(KubernetesApiEndpointProviderType.AwsEks, KubernetesApiEndpointProviderConfigConverter.Serialize(eks));

        object credentials = accountType == AccountType.AmazonWebServicesRoleAccount
            ? new AwsRoleCredentials { AccessKey = "AKIASTATIC", SecretKey = "static-secret", RoleArn = "arn:aws:iam::1:role/account" }
            : new AwsCredentials { AccessKey = "AKIASTATIC", SecretKey = "static-secret" };

        endpoint.SetAccountData(accountType, DeploymentAccountCredentialsConverter.Serialize(credentials));

        return endpoint;
    }

    private static EndpointContext NewEndpoint(KubernetesApiEndpointProviderType providerType, string providerConfig)
    {
        var dto = new KubernetesApiEndpointDto { CommunicationStyle = "KubernetesApi", ClusterUrl = "https://127.0.0.1:6443", Namespace = "default", SkipTlsVerification = "True", ProviderType = providerType, ProviderConfig = providerConfig };

        return new EndpointContext { EndpointJson = JsonSerializer.Serialize(dto) };
    }

    private static int CountOccurrences(string text, string marker) => Regex.Matches(text ?? string.Empty, Regex.Escape(marker)).Count;

    // ── Test doubles around the real runner ─────────────────────────────────

    /// <summary>Records the script file the strategy hands to the process runner, without running it.</summary>
    private sealed class ScriptCapturingRunner : ILocalProcessRunner
    {
        public string ExecutedScript { get; private set; }

        public Task<ScriptExecutionResult> RunAsync(string executable, string arguments, string workDir, CancellationToken ct, TimeSpan? timeout = null, SensitiveValueMasker masker = null, Dictionary<string, string> environmentVariables = null, ScriptOutputSink outputSink = null)
        {
            var scriptPath = Regex.Match(arguments, "\"([^\"]+)\"").Groups[1].Value;

            ExecutedScript = File.ReadAllText(scriptPath);

            return Task.FromResult(new ScriptExecutionResult { Success = true, ExitCode = 0, LogLines = new List<string>() });
        }
    }

    /// <summary>Real <see cref="LocalProcessRunner"/>, with the shim directory first on PATH.</summary>
    private sealed class PathPrependingRunner(ILocalProcessRunner inner, string shimDir) : ILocalProcessRunner
    {
        public Task<ScriptExecutionResult> RunAsync(string executable, string arguments, string workDir, CancellationToken ct, TimeSpan? timeout = null, SensitiveValueMasker masker = null, Dictionary<string, string> environmentVariables = null, ScriptOutputSink outputSink = null)
        {
            var env = new Dictionary<string, string>(environmentVariables ?? new Dictionary<string, string>())
            {
                ["PATH"] = $"{shimDir}:{System.Environment.GetEnvironmentVariable("PATH")}"
            };

            return inner.RunAsync(executable, arguments, workDir, ct, timeout, masker, env, outputSink);
        }
    }

    /// <summary>
    /// Fake <c>kubectl</c> (records $KUBECONFIG and every argument) and fake <c>aws</c> (behaves like
    /// STS: <c>sts assume-role</c> with static keys plus a foreign AWS_SESSION_TOKEN is rejected).
    /// </summary>
    private sealed class ShimDirectory : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"squid-k8s-shims-{Guid.NewGuid():N}");

        private string LogPath => System.IO.Path.Combine(Path, "kubectl-calls.log");

        private readonly HashSet<string> _credentialFilesBefore = CredentialFilesInTmp();

        /// <summary>This run's token: the content that identifies a cred-* file as written by this deploy and not by another process using /tmp.</summary>
        public string Secret { get; } = $"token-secret-{Guid.NewGuid():N}";

        public ShimDirectory()
        {
            Directory.CreateDirectory(Path);

            WriteExecutable("kubectl", $"#!/usr/bin/env bash\necho \"KUBECONFIG=$KUBECONFIG\" >> \"{LogPath}\"\nfor a in \"$@\"; do echo \"ARG=$a\" >> \"{LogPath}\"; done\nif [ \"$1 $2\" = \"config set-credentials\" ]; then printf '# %s\\n' \"$*\" >> \"$KUBECONFIG\"; fi\nexit 0\n");

            WriteExecutable("aws", "#!/usr/bin/env bash\nif [ \"$1\" = \"sts\" ] && [ \"$2\" = \"assume-role\" ]; then\n  if [ -n \"${AWS_SESSION_TOKEN:-}\" ]; then echo \"An error occurred (InvalidClientTokenId) when calling the AssumeRole operation: The security token included in the request is invalid.\" >&2; exit 254; fi\n  echo '{\"Credentials\":{\"AccessKeyId\":\"ASIAASSUMED\",\"SecretAccessKey\":\"assumed-secret\",\"SessionToken\":\"assumed-token\"}}'\n  exit 0\nfi\nexit 0\n");
        }

        // Every /tmp path the context preamble handed to kubectl: the kubeconfig plus cert/key files.
        public List<string> RecordedTempPaths()
        {
            if (!File.Exists(LogPath)) return new List<string>();

            return File.ReadAllLines(LogPath)
                .Select(line => Regex.Match(line, "(/tmp/(kubectl-config|client-cert|client-key|ca-cert)-[A-Za-z0-9]+)").Value)
                .Where(path => path.Length > 0)
                .Distinct()
                .ToList();
        }

        // Recorded paths plus every cred-* secret file that appeared in /tmp since this shim was created and holds this run's secret.
        public List<string> CreatedTempPaths() => RecordedTempPaths().Concat(CredentialFilesInTmp().Except(_credentialFilesBefore).Where(HoldsThisRunsSecret)).Distinct().ToList();

        // Gone or unreadable (another process's file, or one deleted meanwhile) is not this run's.
        private bool HoldsThisRunsSecret(string path)
        {
            try { return File.ReadAllText(path).Contains(Secret, StringComparison.Ordinal); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
        }

        private static HashSet<string> CredentialFilesInTmp() => Directory.GetFiles("/tmp", "cred-*").ToHashSet();

        private void WriteExecutable(string name, string content)
        {
            var file = System.IO.Path.Combine(Path, name);

            File.WriteAllText(file, content);
            File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        // Best-effort: also remove any /tmp file a failing run leaked, so a red run does not pollute the next one.
        public void Dispose()
        {
            foreach (var leaked in CreatedTempPaths())
                TryDelete(() => File.Delete(leaked));

            TryDelete(() => Directory.Delete(Path, recursive: true));
        }

        private static void TryDelete(Action delete)
        {
            try { delete(); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
}
