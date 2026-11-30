using System.Net;
using System.Text.Json;
using Squid.Calamari.Host;
using Squid.Calamari.Kubernetes.Credentials;
using static Squid.Calamari.Tests.Calamari.Kubernetes.Credentials.AksKubeconfigSamples;

namespace Squid.Calamari.Tests.Calamari.Kubernetes.Credentials;

/// <summary>
/// <c>squid-calamari kube-cluster</c> and <c>kube-credential --provider=azure-aks</c> as the kubectl-context script and kubectl
/// call them: argv + credential file in; an owner-only kubeconfig and the cluster's sign-in on stdout, or an ExecCredential;
/// one DIAGNOSIS line when it fails.
/// </summary>
public class KubeClusterCommandTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 11, 30, 8, 0, 0, TimeSpan.Zero);

    private const string ArmToken = """{"token_type":"Bearer","expires_in":3599,"access_token":"arm-token"}""";

    private readonly string _dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"kube-cluster-test-{Guid.NewGuid():N}")).FullName;
    private readonly string _credentialFile = AksClusterProviderTests.WriteCredentialFile(("AZURE_CLIENT_SECRET", "s3cret"));

    private string KubeconfigPath => Path.Combine(_dir, "kubeconfig");

    private sealed record Run(int ExitCode, string Stdout, string Stderr);

    private async Task<Run> ClusterAsync(FakeAws azure, params string[] args)
    {
        var (stdout, stderr) = (new StringWriter(), new StringWriter());
        var handler = new KubeClusterCliCommandHandler(KubeCredentialProviders.Clusters(azure.Client(), new FixedClock(Now)), stdout, stderr, () => new Dictionary<string, string> { ["SQUID_KUBE_CREDENTIAL_FILE"] = _credentialFile });

        var exit = await handler.ExecuteAsync(args, CancellationToken.None);

        return new Run(exit, stdout.ToString(), stderr.ToString());
    }

    private string[] Args => AksClusterProviderTests.ClusterArgs.Append($"--kubeconfig={KubeconfigPath}").ToArray();

    [Fact]
    public async Task EntraIdCluster_WritesAnOwnerOnlyKubeconfig_AndPrintsTheSignIn()
    {
        var run = await ClusterAsync(new FakeAws().Respond(HttpStatusCode.OK, ArmToken).Respond(HttpStatusCode.OK, ArmResponse(EntraIdExec())), Args);

        run.ExitCode.ShouldBe(0, run.Stderr);
        run.Stdout.ShouldBe("microsoft-entra-id" + Environment.NewLine);
        run.Stderr.ShouldBeEmpty();

        var written = await File.ReadAllBytesAsync(KubeconfigPath);
        written.Take(3).ShouldNotBe(new byte[] { 0xEF, 0xBB, 0xBF }, "no byte-order mark in front of the YAML");
        System.Text.Encoding.UTF8.GetString(written).ShouldContain("command: \"/squid/bin/squid-calamari\"");

        if (!OperatingSystem.IsWindows()) File.GetUnixFileMode(KubeconfigPath).ShouldBe(UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    [Fact]
    public async Task ExistingFile_IsReplaced_AndMadeOwnerOnly()
    {
        await File.WriteAllTextAsync(KubeconfigPath, new string('x', 10_000));
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(KubeconfigPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);

        await ClusterAsync(new FakeAws().Respond(HttpStatusCode.OK, ArmToken).Respond(HttpStatusCode.OK, ArmResponse(EntraIdExec())), Args);

        (await File.ReadAllTextAsync(KubeconfigPath)).ShouldNotContain("xxx");
        if (!OperatingSystem.IsWindows()) File.GetUnixFileMode(KubeconfigPath).ShouldBe(UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    [Fact]
    public async Task LocalAccountsCluster_WritesNothing_AndPrintsTheSignIn()
    {
        var run = await ClusterAsync(new FakeAws().Respond(HttpStatusCode.OK, ArmToken).Respond(HttpStatusCode.OK, ArmResponse(LocalAccounts)), Args);

        run.ExitCode.ShouldBe(0);
        run.Stdout.ShouldBe("local-accounts" + Environment.NewLine);
        File.Exists(KubeconfigPath).ShouldBeFalse();
        (run.Stdout + run.Stderr).ShouldNotContain(LocalAccountsClientKey);
    }

    [Fact]
    public async Task Failure_PrintsOneDiagnosisLine_AndWritesNothing()
    {
        var run = await ClusterAsync(new FakeAws().Respond(HttpStatusCode.Unauthorized, """{"error":"invalid_client","error_description":"AADSTS7000215: Invalid client secret provided."}"""), Args);

        run.ExitCode.ShouldBe(1);
        run.Stdout.ShouldBeEmpty();
        run.Stderr.TrimEnd().ShouldBe("DIAGNOSIS: Squid's azure-aks plugin could not get the cluster's kubeconfig: Azure rejected the client secret: AADSTS7000215 — the secret is wrong. Use the secret's value, not its id. (while signing in application client-1 in tenant tenant-1 for https://management.azure.com/.default; Microsoft Entra ID said: AADSTS7000215: Invalid client secret provided.)");
        run.Stderr.ShouldNotContain("s3cret");
        File.Exists(KubeconfigPath).ShouldBeFalse();
    }

    [Theory]
    [InlineData(false, "DIAGNOSIS: Squid's azure-aks plugin could not get the cluster's kubeconfig: --kubeconfig is required.")]
    [InlineData(true, "DIAGNOSIS: Squid's oci-oke plugin could not get the cluster's kubeconfig: Unknown credential provider 'oci-oke'. Known providers: azure-aks, gcp-gke.")]
    public async Task MalformedArguments_AreRefusedBeforeCallingAzure(bool withKubeconfig, string expected)
    {
        var azure = new FakeAws();
        var args = withKubeconfig ? Args.Select(a => a == "--provider=azure-aks" ? "--provider=oci-oke" : a).ToArray() : AksClusterProviderTests.ClusterArgs;

        var run = await ClusterAsync(azure, args);

        run.ExitCode.ShouldBe(1);
        run.Stderr.TrimEnd().ShouldBe(expected);
        azure.Requests.ShouldBeEmpty();
    }

    [Fact]
    public void DefaultRegistry_RegistersKubeCluster()
    {
        CalamariCommandRegistryFactory.CreateDefault().TryGet("kube-cluster", out var cluster).ShouldBeTrue();
        cluster.ShouldBeOfType<KubeClusterCliCommandHandler>();
    }

    // === kube-credential --provider=azure-aks ===

    [Fact]
    public async Task Credential_Aks_PrintsAnExecCredential_ExpiringWhenEntraIdSaid()
    {
        var (stdout, stderr) = (new StringWriter(), new StringWriter());
        var entra = new FakeAws().Respond(HttpStatusCode.OK, """{"token_type":"Bearer","expires_in":4321,"access_token":"eyJ.aks"}""");
        var handler = new KubeCredentialCliCommandHandler(KubeCredentialProviders.Credentials(entra.Client(), new FixedClock(Now)), stdout, stderr, () => new Dictionary<string, string> { ["SQUID_KUBE_CREDENTIAL_FILE"] = _credentialFile, ["KUBERNETES_EXEC_INFO"] = """{"apiVersion":"client.authentication.k8s.io/v1beta1"}""" });

        var exit = await handler.ExecuteAsync(new[] { "kube-credential" }.Concat(AzureAksCredentialProviderTests.SecretArgs).ToArray(), CancellationToken.None);

        exit.ShouldBe(0, stderr.ToString());
        var status = JsonDocument.Parse(stdout.ToString()).RootElement.GetProperty("status");
        status.GetProperty("token").GetString().ShouldBe("eyJ.aks");
        status.GetProperty("expirationTimestamp").GetString().ShouldBe("2026-11-30T09:12:01Z");
        stdout.ToString().ShouldNotContain("s3cret");
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best-effort */ }

        File.Delete(_credentialFile);
    }
}
