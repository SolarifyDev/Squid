using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using Squid.Core.Services.DeploymentExecution.Infrastructure;
using Squid.Core.Services.DeploymentExecution.Kubernetes;
using Squid.Core.Services.DeploymentExecution.Transport;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Execution;
using Squid.Message.Models.Deployments.Machine;

namespace Squid.UnitTests.Services.Deployments.Kubernetes;

/// <summary>
/// Runs a rendered kubectl-context template (KubectlContext.sh or KubectlContextSetup.sh) under
/// real bash with stub <c>kubectl</c> / <c>aws</c> / <c>az</c> / <c>gcloud</c> executables first on
/// PATH. Every stub call is appended to a log as <c>&lt;tool&gt; &lt;args&gt;</c>, so a test can prove
/// what the script did (or never did) without a cluster or cloud account.
/// </summary>
public sealed class KubectlContextScriptHarness : IDisposable
{
    public enum Template { Context, Setup }

    private const string StubKubectl = """
        #!/bin/bash
        echo "kubectl $*" >> "$STUB_LOG"
        case "$1 $2" in
          "get --raw")
            if [ -n "${STUB_API_ERROR:-}" ]; then echo "$STUB_API_ERROR" >&2; exit 1; fi
            echo '{"kind":"APIVersions"}'; exit 0 ;;
          "auth whoami")
            if [ -n "${STUB_WHOAMI:-}" ]; then printf '%s' "$STUB_WHOAMI"; exit 0; fi
            echo 'error: unknown command "whoami" for "kubectl auth"' >&2; exit 1 ;;
        esac
        exit 0
        """;

    // aws answers sts / eks from STUB_* variables and records the ambient credential variables it saw.
    private const string StubCloudCli = """
        #!/bin/bash
        tool="$(basename "$0")"
        echo "$tool $*" >> "$STUB_LOG"
        if [ "$tool" = "aws" ]; then
          echo "aws-env AWS_SESSION_TOKEN=${AWS_SESSION_TOKEN:-<unset>} AWS_PROFILE=${AWS_PROFILE:-<unset>} AWS_DEFAULT_PROFILE=${AWS_DEFAULT_PROFILE:-<unset>}" >> "$STUB_LOG"
          case "$1 $2" in
            "sts assume-role") echo '{"Credentials":{"AccessKeyId":"ASIAASSUMED","SecretAccessKey":"assumed-secret","SessionToken":"assumed-session"}}' ;;
            "sts get-caller-identity")
              if [ -n "${STUB_STS_ERROR:-}" ]; then echo "$STUB_STS_ERROR" >&2; exit 254; fi
              echo "${STUB_ARN:-arn:aws:iam::111122223333:user/ci}" ;;
            "eks describe-cluster")
              if [ -n "${STUB_EKS_ERROR:-}" ]; then echo "$STUB_EKS_ERROR" >&2; exit 254; fi
              echo "${STUB_EKS_ENDPOINT:-https://k8s.example.com:6443}" ;;
          esac
        fi
        exit 0
        """;

    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"squid-kctx-{Guid.NewGuid():N}");
    private readonly Dictionary<string, string> _env;

    public KubectlContextScriptHarness()
    {
        Directory.CreateDirectory(_dir);

        WriteExecutable("kubectl", StubKubectl);

        foreach (var cli in new[] { "aws", "az", "gcloud", "kubelogin" })
            WriteExecutable(cli, StubCloudCli);

        _env = new Dictionary<string, string>
        {
            ["PATH"] = $"{_dir}:{Environment.GetEnvironmentVariable("PATH")}",
            ["STUB_LOG"] = Path.Combine(_dir, "calls.log")
        };
    }

    public string WorkDirectory => _dir;

    public string Stdout { get; private set; } = string.Empty;

    public string Stderr { get; private set; } = string.Empty;

    public int ExitCode { get; private set; }

    public List<string> Calls => File.Exists(_env["STUB_LOG"]) ? File.ReadAllLines(_env["STUB_LOG"]).ToList() : new List<string>();

    public void SetEnv(string key, string value) => _env[key] = value;

    /// <summary>PATH (stubs first), the call log and every stub knob — for running the script through another process runner.</summary>
    public IReadOnlyDictionary<string, string> StubEnvironment => _env;

    public static string Render(Template template, ScriptContext context, string userScript = "echo USER-SCRIPT-RAN")
    {
        var builder = new KubernetesApiContextScriptBuilder();

        return template == Template.Context ? builder.WrapWithContext(userScript, context) : builder.BuildSetupScript(context);
    }

    public async Task<int> RunAsync(string script)
    {
        var scriptPath = Path.Combine(_dir, $"script-{Guid.NewGuid():N}.sh");
        await File.WriteAllTextAsync(scriptPath, script);

        // Like production, the script runs in the step's work directory.
        var startInfo = new ProcessStartInfo("bash", scriptPath) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, WorkingDirectory = _dir };

        foreach (var (key, value) in _env)
            startInfo.Environment[key] = value;

        using var process = System.Diagnostics.Process.Start(startInfo)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(60));

        Stdout = await stdout;
        Stderr = await stderr;
        ExitCode = process.ExitCode;

        return ExitCode;
    }

    public string Diagnostics() => $"exit {ExitCode}\nstub calls:\n{string.Join("\n", Calls)}\n\nstdout:\n{Stdout}\n\nstderr:\n{Stderr}";

    /// <summary>A target named <c>prod-eks</c> whose credentials come from <c>account 'ops' (id 5, &lt;type&gt;)</c>.</summary>
    public static ScriptContext Context(AccountType? accountType, object credentials, KubernetesApiEndpointDto endpoint = null)
    {
        endpoint ??= new KubernetesApiEndpointDto { ClusterUrl = "https://k8s.example.com:6443", Namespace = "default", SkipTlsVerification = "False" };

        var endpointContext = new EndpointContext { TargetName = "prod-eks", EndpointJson = JsonSerializer.Serialize(endpoint) };

        if (accountType.HasValue)
            endpointContext.SetAccountData(accountType.Value, JsonSerializer.Serialize(credentials), $"account 'ops' (id 5, {accountType.Value})");

        return new ScriptContext { Endpoint = endpointContext, Syntax = ScriptSyntax.Bash };
    }

    public static KubernetesApiEndpointDto Endpoint(string clusterUrl = "https://k8s.example.com:6443", KubernetesApiEndpointProviderType providerType = KubernetesApiEndpointProviderType.None, object providerConfig = null, bool usePodServiceAccount = false) => new()
    {
        ClusterUrl = clusterUrl,
        Namespace = "default",
        SkipTlsVerification = "False",
        ProviderType = providerType,
        ProviderConfig = providerConfig == null ? null : JsonSerializer.Serialize(providerConfig),
        UsePodServiceAccount = usePodServiceAccount
    };

    /// <summary>Points the Pod Service Account branch at a test directory instead of the real mount.</summary>
    public static string RedirectPodServiceAccount(string script, string directory) => script.Replace(ShellEscapeHelper.Base64Encode(KubernetesApiAuthentication.PodServiceAccountDirectory), ShellEscapeHelper.Base64Encode(directory), StringComparison.Ordinal);

    private void WriteExecutable(string name, string content)
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllText(path, content.Replace("\r\n", "\n"));

        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best-effort */ }
    }
}
