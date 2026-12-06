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
        if [ "$1" = "config" ] && [ -n "${STUB_REAL_KUBECTL:-}" ]; then exec "$STUB_REAL_KUBECTL" "$@"; fi
        # Without a real kubectl the stub still "writes" the credentials the way kubectl does, so the script's own step of
        # putting each secret into the kubeconfig (in place of its placeholder) has a file to work on.
        if [ "$1 $2" = "config set-credentials" ] && [ -n "${KUBECONFIG:-}" ]; then printf '# %s\n' "$*" >> "$KUBECONFIG"; fi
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

    // aws answers sts / eks from STUB_* variables and records the ambient credential variables it saw. STS answers per
    // region like the real regional endpoints: STUB_STS_ERROR_<region with _> / STUB_ARN_<region with _> win over
    // STUB_STS_ERROR / STUB_ARN (e.g. STUB_STS_ERROR_ap_east_1 for an opt-in region the key's account has not enabled).
    private const string StubCloudCli = """
        #!/bin/bash
        tool="$(basename "$0")"
        echo "$tool $*" >> "$STUB_LOG"
        if [ "$tool" = "aws" ]; then
          # What `--cli-input-json file://...` hands the AWS CLI (the file is gone once the script ends).
          for arg in "$@"; do case "$arg" in file://*) echo "aws-input $(cat "${arg#file://}")" >> "$STUB_LOG" ;; esac; done
          echo "aws-env AWS_SESSION_TOKEN=${AWS_SESSION_TOKEN:-<unset>} AWS_PROFILE=${AWS_PROFILE:-<unset>} AWS_DEFAULT_PROFILE=${AWS_DEFAULT_PROFILE:-<unset>}" >> "$STUB_LOG"
          region=""; prev=""
          for arg in "$@"; do if [ "$prev" = "--region" ]; then region="$arg"; fi; prev="$arg"; done
          case "$1 $2" in
            "sts assume-role") echo '{"Credentials":{"AccessKeyId":"ASIAASSUMED","SecretAccessKey":"assumed-secret","SessionToken":"assumed-session"}}' ;;
            "sts get-caller-identity")
              error_var="STUB_STS_ERROR_${region//-/_}"; error="${!error_var:-${STUB_STS_ERROR:-}}"
              if [ -n "$error" ]; then echo "$error" >&2; exit 254; fi
              arn_var="STUB_ARN_${region//-/_}"
              echo "${!arn_var:-${STUB_ARN:-arn:aws:iam::111122223333:user/ci}}" ;;
            "eks describe-cluster")
              if [ -n "${STUB_EKS_ERROR:-}" ]; then echo "$STUB_EKS_ERROR" >&2; exit 254; fi
              echo "${STUB_EKS_ENDPOINT:-https://k8s.example.com:6443}" ;;
          esac
        fi
        # az / gcloud write the kubeconfig their real get-credentials would: a context whose user holds
        # the credentials (an Entra ID cluster's user signs in through kubelogin).
        if [ "$tool" = "az" ] && [ "$1 $2" = "aks get-credentials" ]; then
          file=""; prev=""
          for arg in "$@"; do if [ "$prev" = "--file" ]; then file="$arg"; fi; prev="$arg"; done
          if [ "${STUB_AKS_AAD:-}" = "true" ]; then
            user='    exec: {apiVersion: client.authentication.k8s.io/v1beta1, command: kubelogin, args: [get-token, --login, devicecode]}'
          else
            user='    token: aks-user-token'
          fi
          printf 'apiVersion: v1\nkind: Config\nclusters:\n- name: aks\n  cluster:\n    server: https://aks.hcp.eastus.azmk8s.io:443\ncontexts:\n- name: aks\n  context:\n    cluster: aks\n    user: clusterUser_rg_aks\ncurrent-context: aks\nusers:\n- name: clusterUser_rg_aks\n  user:\n%s\n' "$user" > "$file"
        fi
        if [ "$tool" = "gcloud" ]; then
          echo "gcloud-env CLOUDSDK_CONFIG=${CLOUDSDK_CONFIG:-<unset>}" >> "$STUB_LOG"
          case "$1 $2 $3" in
            "auth activate-service-account "*)
              key="${3#--key-file=}"
              if [ -s "$key" ]; then echo "gcloud-key-readable" >> "$STUB_LOG"; fi
              mkdir -p "$CLOUDSDK_CONFIG" && echo signed-in > "$CLOUDSDK_CONFIG/credentials" ;;
            "container clusters get-credentials")
              printf 'apiVersion: v1\nkind: Config\nclusters:\n- name: gke_proj_zone_gke\n  cluster:\n    server: https://34.1.2.3\ncontexts:\n- name: gke_proj_zone_gke\n  context:\n    cluster: gke_proj_zone_gke\n    user: gke_proj_zone_gke\ncurrent-context: gke_proj_zone_gke\nusers:\n- name: gke_proj_zone_gke\n  user:\n    exec: {apiVersion: client.authentication.k8s.io/v1beta1, command: gke-gcloud-auth-plugin}\n' > "$KUBECONFIG" ;;
          esac
        fi
        exit 0
        """;

    // squid-calamari as the token plugin: answers kube-diagnose from the same STUB_* variables as the aws stub, with the
    // AWS CLI's error lines (what the real kube-diagnose prints is pinned in Squid.Calamari.Tests), and records the
    // credential variables it was given.
    private const string StubCredentialPlugin = """
        #!/bin/bash
        echo "squid-calamari $*" >> "$STUB_LOG"
        echo "squid-calamari-env AWS_ACCESS_KEY_ID=${AWS_ACCESS_KEY_ID:-<unset>} AWS_SESSION_TOKEN=${AWS_SESSION_TOKEN:-<unset>} AWS_ROLE_ARN=${AWS_ROLE_ARN:-<unset>}" >> "$STUB_LOG"
        # kube-cluster (AKS) answers STUB_AKS_SIGN_IN (Entra ID by default) and, for Entra ID, writes the kubeconfig the
        # real one would: AKS's cluster and a user that runs this plugin. It records whether any Azure secret reached its
        # environment (it must only come through the credential file) and keeps a copy of that file.
        # kube-cluster --provider=gcp-gke (GKE) answers STUB_GKE_SIGN_IN (google-oauth by default) and writes a GKE kubeconfig
        # whose user runs this plugin; it records whether the service account key reached its environment.
        if [ "$1" = "kube-cluster" ] && [ "$2" = "--provider=gcp-gke" ]; then
          echo "squid-calamari-google-env SQUID_KUBE_CREDENTIAL_FILE=${SQUID_KUBE_CREDENTIAL_FILE:+set} GOOGLE_SERVICE_ACCOUNT_KEY=${GOOGLE_SERVICE_ACCOUNT_KEY:-<unset>}" >> "$STUB_LOG"
          if [ -n "${SQUID_KUBE_CREDENTIAL_FILE:-}" ]; then cp "$SQUID_KUBE_CREDENTIAL_FILE" "$(dirname "$STUB_LOG")/kube-cluster-credential.copy"; fi
          if [ -n "${STUB_KUBE_CLUSTER_ERROR:-}" ]; then echo "$STUB_KUBE_CLUSTER_ERROR" >&2; exit 1; fi
          sign_in="${STUB_GKE_SIGN_IN:-google-oauth}"
          if [ "$sign_in" = "google-oauth" ]; then
            kubeconfig=""
            for arg in "$@"; do case "$arg" in --kubeconfig=*) kubeconfig="${arg#--kubeconfig=}" ;; esac; done
            printf 'apiVersion: v1\nkind: Config\nclusters:\n- name: gke_proj_loc_gke\n  cluster:\n    server: https://34.1.2.3\ncontexts:\n- name: gke_proj_loc_gke\n  context:\n    cluster: gke_proj_loc_gke\n    user: gke_proj_loc_gke\ncurrent-context: gke_proj_loc_gke\nusers:\n- name: gke_proj_loc_gke\n  user:\n    exec: {apiVersion: client.authentication.k8s.io/v1beta1, command: "%s", args: [kube-credential, --provider=gcp-gke], env: [{name: SQUID_KUBE_CREDENTIAL_FILE, value: "%s"}]}\n' "$0" "${SQUID_KUBE_CREDENTIAL_FILE:-}" > "$kubeconfig"
          fi
          echo "$sign_in"
          exit 0
        fi
        if [ "$1" = "kube-cluster" ]; then
          echo "squid-calamari-azure-env SQUID_KUBE_CREDENTIAL_FILE=${SQUID_KUBE_CREDENTIAL_FILE:+set} AZURE_CLIENT_SECRET=${AZURE_CLIENT_SECRET:-<unset>} AZURE_FEDERATED_TOKEN=${AZURE_FEDERATED_TOKEN:-<unset>}" >> "$STUB_LOG"
          if [ -n "${SQUID_KUBE_CREDENTIAL_FILE:-}" ]; then cp "$SQUID_KUBE_CREDENTIAL_FILE" "$(dirname "$STUB_LOG")/kube-cluster-credential.copy"; fi
          if [ -n "${STUB_KUBE_CLUSTER_ERROR:-}" ]; then echo "$STUB_KUBE_CLUSTER_ERROR" >&2; exit 1; fi
          sign_in="${STUB_AKS_SIGN_IN:-microsoft-entra-id}"
          if [ "$sign_in" = "microsoft-entra-id" ]; then
            kubeconfig=""
            for arg in "$@"; do case "$arg" in --kubeconfig=*) kubeconfig="${arg#--kubeconfig=}" ;; esac; done
            printf 'apiVersion: v1\nkind: Config\nclusters:\n- name: aks\n  cluster:\n    server: https://aks.hcp.eastus.azmk8s.io:443\ncontexts:\n- name: aks\n  context:\n    cluster: aks\n    user: clusterUser_rg_aks\ncurrent-context: aks\nusers:\n- name: clusterUser_rg_aks\n  user:\n    exec: {apiVersion: client.authentication.k8s.io/v1beta1, command: "%s", args: [kube-credential, --provider=azure-aks], env: [{name: SQUID_KUBE_CREDENTIAL_FILE, value: "%s"}]}\n' "$0" "${SQUID_KUBE_CREDENTIAL_FILE:-}" > "$kubeconfig"
          fi
          echo "$sign_in"
          exit 0
        fi
        # STS answers per region, as the aws stub does; partition-caller-arn asks the partition's default region.
        stub_sts() {
          error_var="STUB_STS_ERROR_${1//-/_}"; error="${!error_var:-${STUB_STS_ERROR:-}}"
          if [ -n "$error" ]; then echo "$error" >&2; exit 1; fi
          arn_var="STUB_ARN_${1//-/_}"
          echo "${!arn_var:-${STUB_ARN:-arn:aws:iam::111122223333:user/ci}}"
        }
        region=""
        for arg in "$@"; do case "$arg" in --region=*) region="${arg#--region=}" ;; esac; done
        case "$1 $2" in
          "kube-diagnose --query=caller-arn") stub_sts "$region" ;;
          "kube-diagnose --query=partition-caller-arn")
            case "$region" in cn-*) stub_sts cn-north-1 ;; us-gov-*) stub_sts us-gov-west-1 ;; *) stub_sts us-east-1 ;; esac ;;
          "kube-diagnose --query=cluster-endpoint")
            if [ -n "${STUB_EKS_ERROR:-}" ]; then echo "$STUB_EKS_ERROR" >&2; exit 1; fi
            echo "${STUB_EKS_ENDPOINT:-https://k8s.example.com:6443}" ;;
        esac
        exit 0
        """;

    // System tools the templates and stubs use; linked into an isolated bin so a test can hide a CLI.
    private static readonly string[] SystemTools = { "base64", "mktemp", "rm", "cat", "python3", "sed", "tr", "grep", "basename", "head", "tail", "env", "mkdir", "printf", "cp", "sleep", "ls", "dirname", "chmod" };

    private static readonly string[] AmbientProxyVariables = { "HTTPS_PROXY", "HTTP_PROXY", "NO_PROXY", "https_proxy", "http_proxy", "no_proxy", "ALL_PROXY", "all_proxy" };

    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"squid-kctx-{Guid.NewGuid():N}");
    private readonly Dictionary<string, string> _env;

    public KubectlContextScriptHarness()
    {
        Directory.CreateDirectory(_dir);

        WriteExecutable("kubectl", StubKubectl);

        foreach (var cli in new[] { "aws", "az", "gcloud", "kubelogin", "gke-gcloud-auth-plugin" })
            WriteExecutable(cli, StubCloudCli);

        _env = new Dictionary<string, string>
        {
            ["PATH"] = $"{_dir}:{Environment.GetEnvironmentVariable("PATH")}",
            ["STUB_LOG"] = Path.Combine(_dir, "calls.log")
        };
    }

    /// <summary>`kubectl config ...` runs the real kubectl, so the kubeconfig the script leaves behind is the one a real run would.</summary>
    public void UseRealKubectlForConfig()
    {
        var real = FindOnHostPath("kubectl") ?? throw new InvalidOperationException("these tests need a real kubectl on PATH to write kubeconfigs (only `kubectl config` runs; no cluster is contacted)");

        _env["STUB_REAL_KUBECTL"] = real;
    }

    /// <summary>Every kubectl call runs the host's real kubectl (no stub, no call log), e.g. against a local API server.</summary>
    public void UseRealKubectl()
    {
        var real = FindOnHostPath("kubectl") ?? throw new InvalidOperationException("these tests need a real kubectl on PATH");
        var stub = Path.Combine(_dir, "kubectl");

        File.Delete(stub);
        File.CreateSymbolicLink(stub, real);
    }

    /// <summary>Removes a CLI: PATH becomes the stubs plus an isolated bin of basic system tools, so a host install cannot leak in.</summary>
    public void HideTool(string name)
    {
        File.Delete(Path.Combine(_dir, name));

        var sysbin = Path.Combine(_dir, "sysbin");
        Directory.CreateDirectory(sysbin);

        foreach (var tool in SystemTools)
        {
            var source = FindOnHostPath(tool);
            var link = Path.Combine(sysbin, tool);

            if (source != null && !File.Exists(link)) File.CreateSymbolicLink(link, source);
        }

        _env["PATH"] = $"{_dir}:{sysbin}";
    }

    private string FindOnHostPath(string name) => (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(':').Where(d => d.Length > 0 && d != _dir).Select(d => Path.Combine(d, name)).FirstOrDefault(File.Exists);

    public string WorkDirectory => _dir;

    public string Stdout { get; private set; } = string.Empty;

    public string Stderr { get; private set; } = string.Empty;

    public int ExitCode { get; private set; }

    public List<string> Calls => File.Exists(_env["STUB_LOG"]) ? File.ReadAllLines(_env["STUB_LOG"]).ToList() : new List<string>();

    public void SetEnv(string key, string value) => _env[key] = value;

    /// <summary>PATH (stubs first), the call log and every stub knob — for running the script through another process runner.</summary>
    public IReadOnlyDictionary<string, string> StubEnvironment => _env;

    /// <summary>A stub squid-calamari in the stub directory, for the builder to hand the script as the token plugin.</summary>
    public string InstallStubCredentialPlugin()
    {
        WriteExecutable(Path.Combine(PluginDirectoryName, "squid-calamari"), StubCredentialPlugin);

        return Path.Combine(PluginDirectory, "squid-calamari");
    }

    /// <summary>
    /// Where a test puts squid-calamari: like the server's /squid/bin, never the directory the kubeconfig is written to.
    /// Recent kubectl stores an exec command under the kubeconfig's directory relative to it, and one in that very
    /// directory as a bare name, which it then looks up on PATH instead.
    /// </summary>
    public string PluginDirectory => Directory.CreateDirectory(Path.Combine(_dir, PluginDirectoryName)).FullName;

    private const string PluginDirectoryName = "plugin-bin";

    /// <param name="credentialPlugin">The squid-calamari the server ships, or null (the default) for a server without one.</param>
    /// <param name="azureCloud">The Azure cloud (Azure CLI name) the server's AZURE_CLOUD_NAME selects; the global cloud by default.</param>
    public static string Render(Template template, ScriptContext context, string userScript = "echo USER-SCRIPT-RAN", string credentialPlugin = null, string azureCloud = "AzureCloud")
    {
        var builder = new KubernetesApiContextScriptBuilder(credentialPlugin, azureCloud);

        return template == Template.Context ? builder.WrapWithContext(userScript, context) : builder.BuildSetupScript(context);
    }

    /// <summary>The PowerShell on this host's PATH, or null (CI's Ubuntu runners have pwsh; not every dev host does).</summary>
    public static string FindPowerShell() => (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(':').Where(d => d.Length > 0).Select(d => Path.Combine(d, "pwsh")).FirstOrDefault(File.Exists);

    public Task<int> RunAsync(string script) => RunAsync(script, "bash", ".sh");

    /// <summary>Runs a rendered KubectlContext.ps1 under the host's pwsh, with the same stubs on PATH.</summary>
    public Task<int> RunPowerShellAsync(string script) => RunAsync(script, FindPowerShell() ?? throw new InvalidOperationException("pwsh is not on PATH"), ".ps1", "-NoProfile", "-NonInteractive", "-File");

    private async Task<int> RunAsync(string script, string shell, string extension, params string[] shellArgs)
    {
        var scriptPath = Path.Combine(_dir, $"script-{Guid.NewGuid():N}{extension}");
        await File.WriteAllTextAsync(scriptPath, script);

        // Like production, the script runs in the step's work directory.
        var startInfo = new ProcessStartInfo(shell) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, WorkingDirectory = _dir };

        foreach (var arg in shellArgs.Append(scriptPath)) startInfo.ArgumentList.Add(arg);

        // A developer's or runner's own proxy must not leak into the script: the templates echo it back.
        foreach (var proxy in AmbientProxyVariables)
            startInfo.Environment.Remove(proxy);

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

    /// <summary>Points the native AKS sign-in at a local Microsoft Entra ID / Azure Resource Manager instead of the global cloud's.</summary>
    public static string RedirectAzure(string script, string authorityHost, string resourceManager) => script
        .Replace(ShellEscapeHelper.Base64Encode(Squid.CloudAuth.Azure.AzureClouds.Public.AuthorityHost.AbsoluteUri), ShellEscapeHelper.Base64Encode(authorityHost), StringComparison.Ordinal)
        .Replace(ShellEscapeHelper.Base64Encode(Squid.CloudAuth.Azure.AzureClouds.Public.ResourceManager.AbsoluteUri), ShellEscapeHelper.Base64Encode(resourceManager), StringComparison.Ordinal);

    /// <param name="gcloudConnectionConfigured">The server's environment sets one of gcloud's connection variables (endpoint override, proxy, ...).</param>
    public static string RenderGke(Template template, ScriptContext context, string userScript, string credentialPlugin, bool gcloudConnectionConfigured)
    {
        var builder = new KubernetesApiContextScriptBuilder(credentialPlugin, "AzureCloud", gcloudConnectionConfigured);

        return template == Template.Context ? builder.WrapWithContext(userScript, context) : builder.BuildSetupScript(context);
    }

    /// <summary>
    /// Points the native GKE sign-in at a local Google: the account's key (rendered with Google's token endpoint, so the server
    /// picks squid-calamari) becomes one whose token_uri is local, and the Kubernetes Engine API endpoint becomes local.
    /// </summary>
    public static string RedirectGoogle(string script, string renderedKeyJson, string localKeyJson, string containerApi) => script
        .Replace(ShellEscapeHelper.Base64Encode(renderedKeyJson), ShellEscapeHelper.Base64Encode(localKeyJson), StringComparison.Ordinal)
        .Replace(ShellEscapeHelper.Base64Encode(Squid.CloudAuth.Google.GoogleEndpoints.ContainerApi), ShellEscapeHelper.Base64Encode(containerApi), StringComparison.Ordinal);

    /// <summary>Points the Pod Service Account branch at a test directory instead of the real mount.</summary>
    public static string RedirectPodServiceAccount(string script, string directory) => script.Replace(ShellEscapeHelper.Base64Encode(KubernetesApiAuthentication.PodServiceAccountDirectory), ShellEscapeHelper.Base64Encode(directory), StringComparison.Ordinal);

    private void WriteExecutable(string name, string content)
    {
        var path = Path.Combine(_dir, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content.Replace("\r\n", "\n"));

        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best-effort */ }
    }
}
