using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.Json;
using Squid.Core.Services.DeploymentExecution.Kubernetes;
using Squid.Core.Services.DeploymentExecution.Transport;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Account;
using Squid.Message.Models.Deployments.Machine;
using static Squid.UnitTests.Services.Deployments.Kubernetes.KubectlContextScriptHarness;

namespace Squid.UnitTests.Services.Deployments.Kubernetes;

/// <summary>
/// E2E (high fidelity): the real kubectl-context templates under bash, the real kubectl and the real squid-calamari built
/// from this branch, with no gcloud and no gke-gcloud-auth-plugin, against <see cref="FakeGoogleServer"/>: a local Google
/// token endpoint that verifies every assertion's signature, audience, scopes and validity window, a local Kubernetes
/// Engine API that describes the cluster (with the API server's real CA, so kubectl verifies TLS), and a local GKE API
/// server that accepts only a token this Google issued with the userinfo.email scope. Covers both templates, zonal and
/// regional clusters, the private endpoint, the DNS-endpoint fallback to gcloud, every failure with its exact verdict,
/// token refresh, parallel isolation, and that the service account key reaches no argv, log, kubeconfig or leftover file.
/// </summary>
[Collection(Squid.UnitTests.Support.KubectlContextScriptCollection.Name)]
public class KubectlContextNativeGkeTokenTests
{
    private const string Email = "deployer@proj-1.iam.gserviceaccount.com";

    private static string RealPlugin => Path.Combine(AppContext.BaseDirectory, "squid-calamari");

    // === Success: no gcloud, no gke-gcloud-auth-plugin; kubectl runs squid-calamari and the cluster accepts the token ===

    [Fact]
    public async Task ServiceAccountKey_InsideTheScript_ClusterAcceptsTheToken_NoGcloud_NoKeyLeaked()
    {
        if (OperatingSystem.IsWindows()) return;

        var account = new FakeGoogleServer.Account(Email);
        await using var google = await FakeGoogleServer.StartAsync(account);
        using var run = NativeRun(out var plugin);

        await run.RunAsync(Script(Template.Context, account, google, CopyKubeconfigThen("\"$KUBECTL_EXE\" get --raw /api"), plugin));

        run.ExitCode.ShouldBe(0, $"{run.Diagnostics()}\n{google.Describe()}");
        google.ApiAccepted.ShouldBeTrue(google.Describe());
        run.Stdout.ShouldContain($"  GKE token:   signed by Squid ({plugin} kube-credential)");
        run.Calls.ShouldNotContain(c => c.StartsWith("gcloud") || c.StartsWith("gke-gcloud-auth-plugin"));

        google.Of("token").Select(r => r.Verdict).ShouldBe(new[] { $"issued to {Email}", $"issued to {Email}" }, "one sign-in for the cluster lookup, one for the token kubectl sends");
        google.Of("clusters.get").Single().Path.ShouldBe("/v1/projects/proj-1/locations/europe-west1-b/clusters/gke-1");

        var exec = KubeconfigExec(CopiedKubeconfig(run), CopiedKubeconfigDirectory(run));
        exec.Command.ShouldBe(plugin);
        exec.Args.ShouldBe(new[] { "kube-credential", "--provider=gcp-gke" });
        exec.Env.Keys.ShouldBe(new[] { "SQUID_KUBE_CREDENTIAL_FILE" });
        exec.Server.ShouldBe(google.ApiServerUrl);
        File.Exists(exec.Env["SQUID_KUBE_CREDENTIAL_FILE"]).ShouldBeFalse("the script deletes the credential file when it ends");
        ReadCredentialFile(Path.Combine(run.WorkDirectory, "credential.copy")).ShouldBe(new Dictionary<string, string> { ["GOOGLE_SERVICE_ACCOUNT_KEY"] = account.KeyJson(google.TokenUri) });

        AssertNoKeyLeaked(run, account, google);
        PluginArgv(run).Select(a => a.Split(' ')[0]).ShouldBe(new[] { "kube-cluster", "kube-credential" });
    }

    [Fact]
    public async Task SetupKubeconfig_AuthenticatesASeparateProcess_WithTheClustersCa()
    {
        if (OperatingSystem.IsWindows()) return;

        var account = new FakeGoogleServer.Account(Email);
        await using var google = await FakeGoogleServer.StartAsync(account);
        using var run = NativeRun(out var plugin);

        await run.RunAsync(Script(Template.Setup, account, google, credentialPlugin: plugin));

        run.ExitCode.ShouldBe(0, run.Diagnostics());
        run.Stdout.ShouldNotContain("SQUID_CLOUDSDK_CONFIG", Case.Sensitive, "no gcloud configuration is made or handed on");

        // Like a PowerShell / Python user script: a new process with only the kubeconfig, no Google variables.
        var (exit, output) = await RunKubectlAsync(SetupKubeconfig(run), "get", "--raw", "/api");

        exit.ShouldBe(0, $"{output}\n{google.Describe()}");
        google.ApiAccepted.ShouldBeTrue(google.Describe());

        var kubeconfig = File.ReadAllText(SetupKubeconfig(run));
        kubeconfig.ShouldNotContain("insecure-skip-tls-verify", Case.Sensitive, "kubectl verifies the API server with the CA GKE returned");
        kubeconfig.ShouldNotContain("PRIVATE KEY");
        File.GetUnixFileMode(SetupKubeconfig(run)).ShouldBe(UnixFileMode.UserRead | UnixFileMode.UserWrite);

        var credentialFile = KubeconfigExec(SetupKubeconfig(run)).Env["SQUID_KUBE_CREDENTIAL_FILE"];
        Path.GetFileName(Path.GetDirectoryName(credentialFile)).ShouldBe(Path.GetFileName(run.WorkDirectory.TrimEnd('/')), "the credential file lives in the step's work directory, deleted with it");
        File.GetUnixFileMode(credentialFile).ShouldBe(UnixFileMode.UserRead | UnixFileMode.UserWrite);
        ReadCredentialFile(credentialFile).ShouldBe(new Dictionary<string, string> { ["GOOGLE_SERVICE_ACCOUNT_KEY"] = account.KeyJson(google.TokenUri) });
        (output + run.Stdout + run.Stderr + string.Join("\n", run.Calls)).ShouldNotContain("PRIVATE KEY");
        Directory.GetFiles(run.WorkDirectory, "gcp-key-*").ShouldBeEmpty();
    }

    [Theory]
    [InlineData("europe-west1-b", null, "europe-west1-b")]
    [InlineData(null, "europe-west1", "europe-west1")]
    [InlineData("europe-west1-b", "europe-west1", "europe-west1")]
    public async Task ZonalAndRegionalClusters_AreAskedForByTheirLocation(string zone, string region, string location)
    {
        if (OperatingSystem.IsWindows()) return;

        var account = new FakeGoogleServer.Account(Email);
        await using var google = await FakeGoogleServer.StartAsync(account);
        google.Cluster = ("proj-1", location, "gke-1");
        using var run = NativeRun(out var plugin);

        await run.RunAsync(Script(Template.Context, account, google, "\"$KUBECTL_EXE\" get --raw /api", plugin, Gke(zone: zone, region: region)));

        run.ExitCode.ShouldBe(0, $"{run.Diagnostics()}\n{google.Describe()}");
        google.Of("clusters.get").Single().Path.ShouldBe($"/v1/projects/proj-1/locations/{location}/clusters/gke-1");
        google.ApiAccepted.ShouldBeTrue(google.Describe());
    }

    [Fact]
    public async Task InternalIp_ReachesThePrivateEndpoint_OfAPrivateCluster()
    {
        if (OperatingSystem.IsWindows()) return;

        var account = new FakeGoogleServer.Account(Email);
        await using var google = await FakeGoogleServer.StartAsync(account);
        google.PrivateCluster = true;
        using var run = NativeRun(out var plugin);

        // The public endpoint is a closed port: only the private endpoint answers.
        await run.RunAsync(Script(Template.Context, account, google, "\"$KUBECTL_EXE\" get --raw /api", plugin, Gke(internalIp: true)));

        run.ExitCode.ShouldBe(0, $"{run.Diagnostics()}\n{google.Describe()}");
        google.ApiAccepted.ShouldBeTrue(google.Describe());
    }

    [Fact]
    public async Task TokenRefresh_EachKubectlRunAsksThePluginAgain_AndGetsAFreshToken()
    {
        if (OperatingSystem.IsWindows()) return;

        var account = new FakeGoogleServer.Account(Email);
        await using var google = await FakeGoogleServer.StartAsync(account);
        google.TokenLifetime = TimeSpan.FromSeconds(2);
        using var run = NativeRun(out var plugin);

        // The first token has expired (the API server would refuse it) by the time the second kubectl asks.
        await run.RunAsync(Script(Template.Context, account, google, "\"$KUBECTL_EXE\" get --raw /api && sleep 2.5 && \"$KUBECTL_EXE\" get --raw /api", plugin));

        run.ExitCode.ShouldBe(0, $"{run.Diagnostics()}\n{google.Describe()}");
        PluginArgv(run).Count(a => a.StartsWith("kube-credential ")).ShouldBe(2, run.Diagnostics());
        google.Of("api").Where(r => r.Verdict.StartsWith("accepted")).Select(r => r.Verdict).Distinct().Count().ShouldBe(2, google.Describe());
    }

    // === DNS endpoint only: gcloud, exactly as before ===

    [Theory]
    [InlineData(Template.Context)]
    [InlineData(Template.Setup)]
    public async Task DnsEndpointOnlyCluster_KeepsGcloud_ExactlyAsBefore(Template template)
    {
        if (OperatingSystem.IsWindows()) return;

        var account = new FakeGoogleServer.Account(Email);
        await using var google = await FakeGoogleServer.StartAsync(account);
        google.DnsEndpointOnly = true;

        // The stub gcloud / gke-gcloud-auth-plugin of the harness stand in for gcloud; the real squid-calamari answers first.
        using var run = new KubectlContextScriptHarness();
        var plugin = ArgvRecordingPlugin(run);

        await run.RunAsync(Script(template, account, google, "kubectl get --raw /api", plugin));

        run.ExitCode.ShouldBe(0, run.Diagnostics());
        run.Stdout.ShouldContain("  GKE cluster 'gke-1' is reachable only through its DNS endpoint: using gcloud");
        run.Stdout.ShouldNotContain("GKE token:");
        google.Of("clusters.get").Count().ShouldBe(1);

        // From here on, exactly the gcloud path of the golden (zone): activate-service-account, get-credentials.
        var cli = run.Calls.Where(c => !c.StartsWith("plugin-argv ")).ToList();
        cli[0].ShouldStartWith("gcloud auth activate-service-account --key-file=");
        cli.ShouldContain("gcloud container clusters get-credentials gke-1 --zone=europe-west1-b --project=proj-1");
        cli.ShouldContain("kubectl config set-context --current --namespace=default");
        Directory.GetFiles(run.WorkDirectory, "kube-cred-*").ShouldBeEmpty("the native attempt's credential file is removed before gcloud takes over");
    }

    // === Failures: each names its real cause ===

    public static IEnumerable<object[]> SignInRefusals() => new[]
    {
        new object[] { "revoked-key", $"Google rejected the key's signature: invalid_grant — the key was deleted or disabled, or it is not a key of {Email}. Create a new JSON key for the service account and update the Google Cloud account." },
        new object[] { "disabled-account", $"Google does not know service account {Email}: invalid_grant — it was deleted or disabled. Enable it, or upload a key of an existing service account to the Google Cloud account." },
        new object[] { "unknown-account", "Google does not know service account stranger@proj-1.iam.gserviceaccount.com: invalid_grant — it was deleted or disabled. Enable it, or upload a key of an existing service account to the Google Cloud account." },
        new object[] { "clock-skew", "Google rejected the assertion's validity period: invalid_grant — the Squid server's clock is wrong. Synchronise the server's clock (NTP)." }
    };

    [Theory]
    [MemberData(nameof(SignInRefusals))]
    public async Task SignInRefused_ScriptFailsWithOneDiagnosis_NamingTheCause_AndNeverDescribesTheCluster(string mode, string cause)
    {
        if (OperatingSystem.IsWindows()) return;

        var registered = new FakeGoogleServer.Account(Email, disabled: mode == "disabled-account");
        var presented = mode switch { "revoked-key" => new FakeGoogleServer.Account(Email), "unknown-account" => new FakeGoogleServer.Account("stranger@proj-1.iam.gserviceaccount.com"), _ => registered };
        await using var google = await FakeGoogleServer.StartAsync(registered);
        google.TokenEndpointClockSkew = mode == "clock-skew" ? TimeSpan.FromHours(2) : TimeSpan.Zero;
        using var run = NativeRun(out var plugin);

        await run.RunAsync(Script(Template.Context, presented, google, KubernetesApiHealthCheckStrategy.HealthCheckScript, plugin));

        run.ExitCode.ShouldNotBe(0, run.Diagnostics());
        Verdict(run).ShouldStartWith($"DIAGNOSIS: Squid's gcp-gke plugin could not get the cluster's kubeconfig: {cause} (while signing in service account ", Case.Sensitive, run.Diagnostics());
        Classify(run).ShouldBe(Verdict(run)["DIAGNOSIS: ".Length..]);
        google.Of("clusters.get").ShouldBeEmpty();
        google.Of("api").ShouldBeEmpty("without a kubeconfig kubectl never reaches the cluster");
        AssertNoKeyLeaked(run, presented, google);
    }

    public static IEnumerable<object[]> ClusterRefusals() => new[]
    {
        new object[] { "wrong-cluster", "GKE cluster 'gke-2' in project 'proj-1', location 'europe-west1-b' was not found: NOT_FOUND — fix the GKE cluster name, project, zone or region on the target." },
        new object[] { "wrong-location", "GKE cluster 'gke-1' in project 'proj-1', location 'us-central1' was not found: NOT_FOUND — fix the GKE cluster name, project, zone or region on the target." },
        new object[] { "wrong-project", $"Google refused service account {Email} access to GKE cluster 'gke-1' in project 'proj-2', location 'europe-west1-b': PERMISSION_DENIED — give it a role with container.clusters.get on the project, such as 'Kubernetes Engine Cluster Viewer' (roles/container.clusterViewer), or fix the GKE project on the target." },
        new object[] { "no-permission", $"Google refused service account {Email} access to GKE cluster 'gke-1' in project 'proj-1', location 'europe-west1-b': PERMISSION_DENIED — give it a role with container.clusters.get on the project, such as 'Kubernetes Engine Cluster Viewer' (roles/container.clusterViewer), or fix the GKE project on the target." },
        new object[] { "api-disabled", "The Kubernetes Engine API is not enabled in project 'proj-1': SERVICE_DISABLED — enable container.googleapis.com in the project, or fix the GKE project on the target." },
        new object[] { "not-private", "GKE cluster 'gke-1' in project 'proj-1', location 'europe-west1-b' is not a private cluster, but the target uses the cluster's internal IP. Turn off 'Use cluster internal IP' on the target." }
    };

    [Theory]
    [MemberData(nameof(ClusterRefusals))]
    public async Task ClusterRefused_ScriptFailsWithOneDiagnosis_NamingTheFieldToFix(string mode, string cause)
    {
        if (OperatingSystem.IsWindows()) return;

        var account = new FakeGoogleServer.Account(Email, mayGetCluster: mode != "no-permission");
        await using var google = await FakeGoogleServer.StartAsync(account);
        google.ApiDisabled = mode == "api-disabled";
        using var run = NativeRun(out var plugin);

        var gke = Gke(cluster: mode == "wrong-cluster" ? "gke-2" : "gke-1", project: mode == "wrong-project" ? "proj-2" : "proj-1", zone: mode == "wrong-location" ? "us-central1" : "europe-west1-b", internalIp: mode == "not-private");

        await run.RunAsync(Script(Template.Context, account, google, "\"$KUBECTL_EXE\" get --raw /api", plugin, gke));

        run.ExitCode.ShouldNotBe(0, run.Diagnostics());
        Verdict(run).ShouldStartWith($"DIAGNOSIS: Squid's gcp-gke plugin could not get the cluster's kubeconfig: {cause}", Case.Sensitive, run.Diagnostics());
        Classify(run).ShouldBe(Verdict(run)["DIAGNOSIS: ".Length..]);
        google.Of("api").ShouldBeEmpty();
        AssertNoKeyLeaked(run, account, google);
    }

    [Fact]
    public async Task ExpiredToken_ClusterClockAhead_IsRejected_AsUnauthorized()
    {
        if (OperatingSystem.IsWindows()) return;

        var account = new FakeGoogleServer.Account(Email);
        await using var google = await FakeGoogleServer.StartAsync(account);
        google.ApiServerClockSkew = TimeSpan.FromHours(2);
        using var run = NativeRun(out var plugin);

        await run.RunAsync(Script(Template.Context, account, google, "\"$KUBECTL_EXE\" get --raw /api", plugin));

        run.ExitCode.ShouldNotBe(0, run.Diagnostics());
        google.Of("api").ShouldAllBe(r => r.Verdict.StartsWith("rejected: token expired at"), google.Describe());
        run.Stderr.ShouldContain("You must be logged in to the server", Case.Sensitive, run.Diagnostics());
    }

    [Fact]
    public async Task TokenEndpointUnreachable_PluginFails_SayingCheckTheNetwork_NotAMissingTool()
    {
        if (OperatingSystem.IsWindows()) return;

        var account = new FakeGoogleServer.Account(Email);
        using var run = NativeRun(out var plugin);
        var closed = $"http://127.0.0.1:{FakeEksApiServer.FreePort()}/";

        await run.RunAsync(RedirectGoogle(Render(Template.Context, GoogleCloud(account), "true", plugin), RenderedKey(account), account.KeyJson(closed + "token"), closed));

        run.ExitCode.ShouldNotBe(0, run.Diagnostics());
        Classify(run).ShouldStartWith($"Squid's gcp-gke plugin could not get the cluster's kubeconfig: Squid could not reach Google at {closed}token while signing in service account {Email} at {closed}token: ");
        Classify(run).ShouldEndWith("Check that the Squid server can reach Google Cloud (proxy, firewall, DNS).");
        run.Stderr.ShouldNotContain("not installed");
    }

    [Fact]
    public async Task TokenEndpointHangs_PluginGivesUpWithinItsTimeout_AndSaysSo()
    {
        if (OperatingSystem.IsWindows()) return;

        var account = new FakeGoogleServer.Account(Email);
        await using var google = await FakeGoogleServer.StartAsync(account);
        google.TokenDelay = TimeSpan.FromMinutes(5);
        var credentialFile = WriteCredentialFile(("GOOGLE_SERVICE_ACCOUNT_KEY", account.KeyJson(google.TokenUri)));

        try
        {
            var watch = Stopwatch.StartNew();
            var (exit, stdout, stderr) = await RunPluginAsync(new[] { "kube-credential", "--provider=gcp-gke" }, new() { ["SQUID_KUBE_CREDENTIAL_FILE"] = credentialFile }, TimeSpan.FromSeconds(90));

            exit.ShouldBe(1, stderr);
            watch.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(60), "every Google call is bounded by the plugin's 30 second HTTP timeout");
            stdout.ShouldBeEmpty();
            stderr.Trim().ShouldBe($"DIAGNOSIS: Squid's gcp-gke credential plugin could not get a Kubernetes token: Squid could not reach Google at {google.TokenUri} while signing in service account {Email} at {google.TokenUri}: The request was canceled due to the configured HttpClient.Timeout of 30 seconds elapsing. Check that the Squid server can reach Google Cloud (proxy, firewall, DNS).");
        }
        finally
        {
            File.Delete(credentialFile);
        }
    }

    [Theory]
    [InlineData(new[] { "kube-credential", "--provider=gcp-gke" }, "DIAGNOSIS: Squid's gcp-gke credential plugin could not get a Kubernetes token: the service account's JSON key (GOOGLE_SERVICE_ACCOUNT_KEY) was not passed to the credential plugin.")]
    [InlineData(new[] { "kube-cluster", "--provider=gcp-gke", "--project=p" }, "DIAGNOSIS: Squid's gcp-gke plugin could not get the cluster's kubeconfig: --kubeconfig is required.")]
    [InlineData(new[] { "kube-cluster", "--provider=gcp-gke", "--kubeconfig=/tmp/never-written-gke" }, "DIAGNOSIS: Squid's gcp-gke plugin could not get the cluster's kubeconfig: the service account's JSON key (GOOGLE_SERVICE_ACCOUNT_KEY) was not passed to the credential plugin.")]
    public async Task MalformedArguments_RealBinary_ExitsNonZeroWithOneDiagnosisLine(string[] args, string expected)
    {
        if (OperatingSystem.IsWindows()) return;

        var (exit, stdout, stderr) = await RunPluginAsync(args, new(), TimeSpan.FromSeconds(60));

        exit.ShouldBe(1);
        stdout.ShouldBeEmpty();
        stderr.Trim().ShouldBe(expected);
        File.Exists("/tmp/never-written-gke").ShouldBeFalse();
    }

    [Fact]
    public async Task MissingClusterOption_RealBinary_WritesNothing()
    {
        if (OperatingSystem.IsWindows()) return;

        var account = new FakeGoogleServer.Account(Email);
        var credentialFile = WriteCredentialFile(("GOOGLE_SERVICE_ACCOUNT_KEY", account.KeyJson("https://oauth2.googleapis.com/token")));
        var kubeconfig = Path.Combine(Path.GetTempPath(), $"never-written-{Guid.NewGuid():N}");

        try
        {
            var (exit, stdout, stderr) = await RunPluginAsync(new[] { "kube-cluster", "--provider=gcp-gke", $"--kubeconfig={kubeconfig}", "--container-api=https://container.googleapis.com/", "--project=p", "--location=l", "--exec-command=/squid/bin/squid-calamari" }, new() { ["SQUID_KUBE_CREDENTIAL_FILE"] = credentialFile }, TimeSpan.FromSeconds(60));

            exit.ShouldBe(1);
            stdout.ShouldBeEmpty();
            stderr.Trim().ShouldBe("DIAGNOSIS: Squid's gcp-gke plugin could not get the cluster's kubeconfig: --cluster-name is required.");
            File.Exists(kubeconfig).ShouldBeFalse();
            stderr.ShouldNotContain("PRIVATE KEY");
        }
        finally
        {
            File.Delete(credentialFile);
            account.Key.Dispose();
        }
    }

    // === Stability: parallel identities never cross-contaminate ===

    [Fact]
    public async Task ParallelTokens_ForDifferentServiceAccounts_EachCarriesItsOwnIdentity()
    {
        if (OperatingSystem.IsWindows()) return;

        var accounts = Enumerable.Range(1, 8).Select(i => new FakeGoogleServer.Account($"deployer-{i}@proj-1.iam.gserviceaccount.com")).ToArray();
        await using var google = await FakeGoogleServer.StartAsync(accounts);
        var files = accounts.Select(a => WriteCredentialFile(("GOOGLE_SERVICE_ACCOUNT_KEY", a.KeyJson(google.TokenUri)))).ToArray();

        try
        {
            var runs = await Task.WhenAll(accounts.Select((_, i) => RunPluginAsync(new[] { "kube-credential", "--provider=gcp-gke" }, new() { ["SQUID_KUBE_CREDENTIAL_FILE"] = files[i] }, TimeSpan.FromSeconds(120))));

            for (var i = 0; i < accounts.Length; i++)
            {
                runs[i].ExitCode.ShouldBe(0, runs[i].Stderr);

                var token = JsonDocument.Parse(runs[i].Stdout).RootElement.GetProperty("status").GetProperty("token").GetString();

                google.EmailOf(token).ShouldBe(accounts[i].Email);
                (await GetApiAsync(google, token)).ShouldBe(HttpStatusCode.OK, google.Describe());
            }
        }
        finally
        {
            foreach (var file in files) File.Delete(file);
        }
    }

    [Fact]
    public async Task ConsecutiveRuns_EachGetsItsOwnCredentialFile_AndNoneIsLeftBehind()
    {
        if (OperatingSystem.IsWindows()) return;

        var account = new FakeGoogleServer.Account(Email);
        await using var google = await FakeGoogleServer.StartAsync(account);
        var credentialFiles = new List<string>();

        for (var i = 0; i < 2; i++)
        {
            using var run = NativeRun(out var plugin);

            await run.RunAsync(Script(Template.Context, account, google, "echo \"CREDENTIAL-FILE=$KUBE_CREDENTIAL_FILE\" && \"$KUBECTL_EXE\" get --raw /api", plugin));

            run.ExitCode.ShouldBe(0, run.Diagnostics());
            credentialFiles.Add(run.Stdout.Split('\n').Single(l => l.StartsWith("CREDENTIAL-FILE="))["CREDENTIAL-FILE=".Length..]);
        }

        credentialFiles.Distinct().Count().ShouldBe(2);
        credentialFiles.ShouldAllBe(f => !File.Exists(f));
        LeakedFiles(PrivateKeyLine(account)).ShouldBeEmpty();
    }

    // === Contexts ===

    private static KubernetesApiGcpGkeConfig Gke(string cluster = "gke-1", string project = "proj-1", string zone = "europe-west1-b", string region = null, bool internalIp = false) => new() { ClusterName = cluster, Project = project, Zone = zone, Region = region, UseClusterInternalIp = internalIp ? "True" : "False" };

    // Rendered with Google's own token endpoint (so the server picks squid-calamari), then redirected to the local Google.
    private static string RenderedKey(FakeGoogleServer.Account account) => account.KeyJson("https://oauth2.googleapis.com/token");

    private static ScriptContext GoogleCloud(FakeGoogleServer.Account account, KubernetesApiGcpGkeConfig gke = null) => Context(AccountType.GoogleCloudAccount, new GcpCredentials { JsonKey = RenderedKey(account) }, Endpoint(clusterUrl: "", providerType: KubernetesApiEndpointProviderType.GcpGke, providerConfig: gke ?? Gke()));

    private static string Script(Template template, FakeGoogleServer.Account account, FakeGoogleServer google, string userScript = "echo USER-SCRIPT-RAN", string credentialPlugin = null, KubernetesApiGcpGkeConfig gke = null) => RedirectGoogle(Render(template, GoogleCloud(account, gke), userScript, credentialPlugin), RenderedKey(account), account.KeyJson(google.TokenUri), google.Url);

    // === Helpers ===

    /// <summary>Real kubectl, no gcloud or gke-gcloud-auth-plugin, and the real squid-calamari behind a wrapper that records each argv.</summary>
    private static KubectlContextScriptHarness NativeRun(out string plugin)
    {
        var run = new KubectlContextScriptHarness();
        run.UseRealKubectl();
        run.HideTool("gcloud");
        run.HideTool("gke-gcloud-auth-plugin");

        plugin = ArgvRecordingPlugin(run);

        return run;
    }

    private static string ArgvRecordingPlugin(KubectlContextScriptHarness run)
    {
        var plugin = Path.Combine(run.PluginDirectory, "squid-calamari-argv");
        File.WriteAllText(plugin, $"#!/bin/bash\nprintf 'plugin-argv %s\\n' \"$*\" >> \"$STUB_LOG\"\nexec '{RealPlugin}' \"$@\"\n");
        File.SetUnixFileMode(plugin, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        if (Environment.GetEnvironmentVariable("DOTNET_ROOT") is { Length: > 0 } dotnetRoot) run.SetEnv("DOTNET_ROOT", dotnetRoot);

        return plugin;
    }

    private static string CopyKubeconfigThen(string command) => $"cp \"$KUBECONFIG\" \"$PWD/kubeconfig.copy\"; printf %s \"${{KUBECONFIG%/*}}\" > \"$PWD/kubeconfig.dir\"; if [ -n \"${{KUBE_CREDENTIAL_FILE:-}}\" ]; then cp \"$KUBE_CREDENTIAL_FILE\" \"$PWD/credential.copy\"; fi; {command}";

    private static IEnumerable<string> PluginArgv(KubectlContextScriptHarness run) => run.Calls.Where(c => c.StartsWith("plugin-argv ")).Select(c => c["plugin-argv ".Length..]);

    private static string SetupKubeconfig(KubectlContextScriptHarness run) => run.Stdout.Split('\n').Single(l => l.StartsWith("SQUID_KUBECONFIG="))["SQUID_KUBECONFIG=".Length..].Trim();

    private static string Verdict(KubectlContextScriptHarness run) => run.Stderr.Split('\n').FirstOrDefault(l => l.StartsWith("DIAGNOSIS: "));

    private static string Classify(KubectlContextScriptHarness run) => KubernetesConnectionFailureClassifier.Classify((run.Stdout + "\n" + run.Stderr).Split('\n'));

    private static Dictionary<string, string> ReadCredentialFile(string path) => File.ReadAllLines(path).Where(l => l.Contains('=')).ToDictionary(l => l[..l.IndexOf('=')], l => Encoding.UTF8.GetString(Convert.FromBase64String(l[(l.IndexOf('=') + 1)..])));

    private static string WriteCredentialFile(params (string Name, string Value)[] entries)
    {
        var path = Path.Combine(Path.GetTempPath(), $"kube-cred-test-{Guid.NewGuid():N}");
        File.WriteAllLines(path, entries.Select(e => $"{e.Name}={Convert.ToBase64String(Encoding.UTF8.GetBytes(e.Value))}"));

        return path;
    }

    private static async Task<HttpStatusCode> GetApiAsync(FakeGoogleServer google, string token)
    {
        using var http = new System.Net.Http.HttpClient(new System.Net.Http.HttpClientHandler { ServerCertificateCustomValidationCallback = (_, _, _, _) => true });
        using var request = new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Get, google.ApiServerUrl + "/api");
        request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + token);

        return (await http.SendAsync(request).WaitAsync(TimeSpan.FromSeconds(30))).StatusCode;
    }

    /// <summary>A line of the private key's PEM body: unique to this key, and in every form the key is written as JSON.</summary>
    private static string PrivateKeyLine(FakeGoogleServer.Account account) => account.Key.ExportPkcs8PrivateKeyPem().Split('\n')[1];

    /// <summary>The key appears in no argv, no output or log, and no file left in the work or temp directory.</summary>
    private static void AssertNoKeyLeaked(KubectlContextScriptHarness run, FakeGoogleServer.Account account, FakeGoogleServer google)
    {
        foreach (var secret in new[] { PrivateKeyLine(account), account.KeyJson(google.TokenUri), RenderedKey(account), Convert.ToBase64String(Encoding.UTF8.GetBytes(account.KeyJson(google.TokenUri))) })
        {
            PluginArgv(run).ShouldNotContain(a => a.Contains(secret));
            run.Calls.ShouldNotContain(c => c.Contains(secret), "no kubectl / plugin argv carries the key");
            (run.Stdout + run.Stderr).ShouldNotContain(secret);
        }

        LeakedFiles(PrivateKeyLine(account), run.WorkDirectory).ShouldBeEmpty();
        LeakedFiles(Convert.ToBase64String(Encoding.UTF8.GetBytes(account.KeyJson(google.TokenUri))), run.WorkDirectory).ShouldBeEmpty();
    }

    private static List<string> LeakedFiles(string secret, string workDirectory = null)
    {
        var temp = new[] { "/tmp", Path.GetTempPath() }.Distinct().SelectMany(d => Directory.GetFiles(d).Where(f => Path.GetFileName(f).StartsWith("kube-cred-") || Path.GetFileName(f).StartsWith("kubectl-config-") || Path.GetFileName(f).StartsWith("gcp-key-")));
        var work = workDirectory == null ? Enumerable.Empty<string>() : Directory.GetFiles(workDirectory, "*", SearchOption.AllDirectories).Where(f => !Path.GetFileName(f).StartsWith("script-") && Path.GetFileName(f) != "calls.log" && Path.GetFileName(f) != "credential.copy");

        return temp.Where(f => !Path.GetFileName(f).StartsWith("kube-cred-test-")).Concat(work).Where(f => SafeRead(f).Contains(secret)).ToList();
    }

    private static string SafeRead(string path)
    {
        try { return File.ReadAllText(path); } catch { return string.Empty; }
    }

    private sealed record ExecConfig(string Command, string[] Args, Dictionary<string, string> Env, string Server);

    /// <summary>The <c>exec</c> of the current context's user and its cluster's server, read back by the real kubectl.</summary>
    private static ExecConfig KubeconfigExec(string kubeconfig, string writtenIn = null)
    {
        var (exit, json) = RunKubectlAsync(kubeconfig, "config", "view", "--raw", "-o", "json").GetAwaiter().GetResult();

        exit.ShouldBe(0, json);

        var root = JsonDocument.Parse(json).RootElement;
        var current = root.GetProperty("current-context").GetString();
        var context = root.GetProperty("contexts").EnumerateArray().Single(c => c.GetProperty("name").GetString() == current).GetProperty("context");
        var exec = root.GetProperty("users").EnumerateArray().Single(u => u.GetProperty("name").GetString() == context.GetProperty("user").GetString()).GetProperty("user").GetProperty("exec");
        var server = root.GetProperty("clusters").EnumerateArray().Single(c => c.GetProperty("name").GetString() == context.GetProperty("cluster").GetString()).GetProperty("cluster").GetProperty("server").GetString();
        var args = exec.TryGetProperty("args", out var a) && a.ValueKind == JsonValueKind.Array ? a.EnumerateArray().Select(x => x.GetString()).ToArray() : Array.Empty<string>();
        var env = exec.TryGetProperty("env", out var e) && e.ValueKind == JsonValueKind.Array ? e.EnumerateArray().ToDictionary(x => x.GetProperty("name").GetString(), x => x.GetProperty("value").GetString()) : new Dictionary<string, string>();

        return new ExecConfig(ResolveExecCommand(writtenIn ?? Path.GetDirectoryName(Path.GetFullPath(kubeconfig))!, exec.GetProperty("command").GetString()), args, env, server);
    }

    /// <summary>
    /// The executable kubectl runs: recent kubectl stores a command under the kubeconfig's directory relative to it, and
    /// resolves a command containing a '/' against that directory again (a bare name is looked up on PATH).
    /// </summary>
    private static string ResolveExecCommand(string kubeconfigDirectory, string command) => command.Contains('/') && !Path.IsPathRooted(command) ? Path.GetFullPath(Path.Combine(kubeconfigDirectory, command)) : command;

    private static string CopiedKubeconfig(KubectlContextScriptHarness run) => Path.Combine(run.WorkDirectory, "kubeconfig.copy");

    private static string CopiedKubeconfigDirectory(KubectlContextScriptHarness run) => File.ReadAllText(Path.Combine(run.WorkDirectory, "kubeconfig.dir")).Trim();

    private static async Task<(int ExitCode, string Output)> RunKubectlAsync(string kubeconfig, params string[] args)
    {
        var kubectl = (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(':').Select(d => Path.Combine(d, "kubectl")).FirstOrDefault(File.Exists) ?? throw new InvalidOperationException("these tests need a real kubectl on PATH");
        var (exit, stdout, stderr) = await RunAsync(kubectl, new[] { "--kubeconfig", kubeconfig }.Concat(args), new(), TimeSpan.FromSeconds(60));

        return (exit, stdout + stderr);
    }

    private static Task<(int ExitCode, string Stdout, string Stderr)> RunPluginAsync(IEnumerable<string> args, Dictionary<string, string> env, TimeSpan bound) => RunAsync(RealPlugin, args, env, bound);

    /// <summary>A process with a clean environment (PATH, HOME, DOTNET_ROOT and <paramref name="env"/> only).</summary>
    private static async Task<(int ExitCode, string Stdout, string Stderr)> RunAsync(string file, IEnumerable<string> args, Dictionary<string, string> env, TimeSpan bound)
    {
        var startInfo = new ProcessStartInfo(file) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };

        foreach (var arg in args) startInfo.ArgumentList.Add(arg);

        startInfo.Environment.Clear();
        startInfo.Environment["PATH"] = "/usr/bin:/bin";
        startInfo.Environment["HOME"] = Path.GetTempPath();

        if (Environment.GetEnvironmentVariable("DOTNET_ROOT") is { Length: > 0 } dotnetRoot) startInfo.Environment["DOTNET_ROOT"] = dotnetRoot;

        foreach (var (key, value) in env) startInfo.Environment[key] = value;

        using var process = System.Diagnostics.Process.Start(startInfo)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();

        try
        {
            await process.WaitForExitAsync().WaitAsync(bound);
        }
        catch (TimeoutException)
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException($"{Path.GetFileName(file)} {string.Join(' ', startInfo.ArgumentList)} did not exit within {bound}");
        }

        return (process.ExitCode, await stdout, await stderr);
    }
}
