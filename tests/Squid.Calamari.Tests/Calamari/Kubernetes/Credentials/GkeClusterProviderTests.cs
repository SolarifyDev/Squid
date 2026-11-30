using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Squid.Calamari.Host;
using Squid.Calamari.Kubernetes.Credentials;
using Squid.Calamari.Kubernetes.Credentials.Providers.GcpGke;
using YamlDotNet.RepresentationModel;

namespace Squid.Calamari.Tests.Calamari.Kubernetes.Credentials;

/// <summary>
/// <c>kube-cluster --provider=gcp-gke</c> in place of <c>gcloud auth activate-service-account</c> + <c>gcloud container
/// clusters get-credentials</c>: one sign-in, one clusters.get with that token, the kubeconfig gcloud writes with its user
/// running <c>kube-credential</c>; gcloud's endpoint checks (internal IP of a private cluster); a DNS-endpoint-only cluster
/// left to gcloud; every refusal named. Google is a <see cref="FakeAws"/>.
/// </summary>
public class GkeClusterProviderTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 11, 30, 8, 0, 0, TimeSpan.Zero);

    private const string Ca = "LS0tLS1CRUdJTiBDRVJUSUZJQ0FURS0tLS0tCk1JSUMtZmFrZQotLS0tLUVORCBDRVJUSUZJQ0FURS0tLS0tCg==";

    internal static readonly string[] ClusterArgs = { "--provider=gcp-gke", "--container-api=https://container.googleapis.com/", "--project=proj-1", "--location=europe-west1-b", "--cluster-name=gke-1", "--exec-command=/squid/bin/squid-calamari" };

    private readonly RSA _rsa = RSA.Create(2048);
    private readonly string _credentialFile;
    private readonly string _dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"kube-cluster-gke-test-{Guid.NewGuid():N}")).FullName;

    public GkeClusterProviderTests()
    {
        _credentialFile = AksClusterProviderTests.WriteCredentialFile((GoogleServiceAccount.KeyVariable, GcpGkeCredentialProviderTests.KeyJson(_rsa)));
    }

    public void Dispose()
    {
        File.Delete(_credentialFile);
        Directory.Delete(_dir, recursive: true);
        _rsa.Dispose();
    }

    private Dictionary<string, string> Env => new() { [KubeCredentialRequest.CredentialFileVariable] = _credentialFile };

    internal static string Cluster(string endpoint = "34.78.1.2", string privateEndpoint = null, bool privateCluster = false, string ca = Ca, bool? ipEndpoints = null, string status = "RUNNING")
    {
        var cluster = new Dictionary<string, object> { ["name"] = "gke-1", ["status"] = status, ["masterAuth"] = ca == null ? new Dictionary<string, object>() : new Dictionary<string, object> { ["clusterCaCertificate"] = ca } };

        if (endpoint != null) cluster["endpoint"] = endpoint;
        if (privateCluster) cluster["privateClusterConfig"] = privateEndpoint == null ? new Dictionary<string, object> { ["enablePrivateNodes"] = true } : new Dictionary<string, object> { ["enablePrivateNodes"] = true, ["privateEndpoint"] = privateEndpoint };
        if (ipEndpoints != null) cluster["controlPlaneEndpointsConfig"] = new Dictionary<string, object> { ["ipEndpointsConfig"] = new Dictionary<string, object> { ["enabled"] = ipEndpoints.Value }, ["dnsEndpointConfig"] = new Dictionary<string, object> { ["endpoint"] = "gke-1.europe-west1.gke.goog" } };

        return JsonSerializer.Serialize(cluster);
    }

    private static string ApiError(int code, string status, string message, string reason = null) => JsonSerializer.Serialize(new { error = new { code, message, status, details = reason == null ? Array.Empty<object>() : new object[] { new Dictionary<string, object> { ["@type"] = "type.googleapis.com/google.rpc.ErrorInfo", ["reason"] = reason, ["domain"] = "googleapis.com" } } } });

    private static FakeAws Google(HttpStatusCode status, string cluster) => new FakeAws().Respond(HttpStatusCode.OK, GcpGkeCredentialProviderTests.TokenResponse).Respond(status, cluster);

    private async Task<KubeClusterConfig> GetAsync(FakeAws google, string[] args = null, Dictionary<string, string> env = null) => await new GkeClusterProvider(google.Client(), new FixedClock(Now)).GetKubeconfigAsync(KubeCredentialRequest.Parse(args ?? ClusterArgs, env ?? Env), CancellationToken.None);

    private static string[] With(params string[] overrides) => ClusterArgs.Where(a => !overrides.Any(o => a.StartsWith(o.Contains('=') ? o[..(o.IndexOf('=') + 1)] : o))).Concat(overrides).ToArray();

    [Fact]
    public async Task SignsIn_DescribesTheCluster_WithThatToken_AndWritesGcloudsKubeconfig()
    {
        var google = Google(HttpStatusCode.OK, Cluster());

        var cluster = await GetAsync(google);

        google.Requests.Count.ShouldBe(2);
        google.Requests[0].Request.RequestUri!.ToString().ShouldBe("https://oauth2.googleapis.com/token");

        var get = google.Requests[1].Request;
        get.Method.ShouldBe(HttpMethod.Get);
        get.RequestUri!.ToString().ShouldBe("https://container.googleapis.com/v1/projects/proj-1/locations/europe-west1-b/clusters/gke-1");
        get.Headers.Authorization!.ToString().ShouldBe("Bearer ya29.gke-token");

        cluster.SignIn.ShouldBe("google-oauth");

        var kubeconfig = Yaml(cluster.Kubeconfig);
        Scalar(kubeconfig, "current-context").ShouldBe("gke_proj-1_europe-west1-b_gke-1");
        var entry = (YamlMappingNode)Sequence(kubeconfig, "clusters").Single();
        Scalar(entry, "name").ShouldBe("gke_proj-1_europe-west1-b_gke-1");
        Scalar((YamlMappingNode)entry.Children[new YamlScalarNode("cluster")], "server").ShouldBe("https://34.78.1.2");
        Scalar((YamlMappingNode)entry.Children[new YamlScalarNode("cluster")], "certificate-authority-data").ShouldBe(Ca);

        var context = (YamlMappingNode)((YamlMappingNode)Sequence(kubeconfig, "contexts").Single()).Children[new YamlScalarNode("context")];
        Scalar(context, "cluster").ShouldBe("gke_proj-1_europe-west1-b_gke-1");
        Scalar(context, "user").ShouldBe("gke_proj-1_europe-west1-b_gke-1");

        var exec = (YamlMappingNode)((YamlMappingNode)((YamlMappingNode)Sequence(kubeconfig, "users").Single()).Children[new YamlScalarNode("user")]).Children[new YamlScalarNode("exec")];
        Scalar(exec, "apiVersion").ShouldBe("client.authentication.k8s.io/v1beta1");
        Scalar(exec, "command").ShouldBe("/squid/bin/squid-calamari");
        Sequence(exec, "args").Cast<YamlScalarNode>().Select(a => a.Value).ShouldBe(new[] { "kube-credential", "--provider=gcp-gke" });
        var env = (YamlMappingNode)Sequence(exec, "env").Single();
        Scalar(env, "name").ShouldBe("SQUID_KUBE_CREDENTIAL_FILE");
        Scalar(env, "value").ShouldBe(_credentialFile);
        Scalar(exec, "interactiveMode").ShouldBe("Never");
        Scalar(exec, "provideClusterInfo").ShouldBe("false");

        cluster.Kubeconfig.ShouldNotContain("PRIVATE KEY");
        cluster.Kubeconfig.ShouldNotContain("ya29.gke-token");
        cluster.Kubeconfig.ShouldNotContain("gke-gcloud-auth-plugin");
    }

    [Fact]
    public async Task RegionalCluster_IsAskedForByItsRegion()
    {
        var google = Google(HttpStatusCode.OK, Cluster());

        var cluster = await GetAsync(google, With("--location=europe-west1"));

        google.Requests[1].Request.RequestUri!.ToString().ShouldBe("https://container.googleapis.com/v1/projects/proj-1/locations/europe-west1/clusters/gke-1");
        Scalar(Yaml(cluster.Kubeconfig), "current-context").ShouldBe("gke_proj-1_europe-west1_gke-1");
    }

    [Fact]
    public async Task PathSegments_AreEscaped()
    {
        var google = Google(HttpStatusCode.NotFound, ApiError(404, "NOT_FOUND", "Not found"));

        await Should.ThrowAsync<KubeCredentialException>(() => GetAsync(google, With("--cluster-name=a/b?c")));

        google.Requests[1].Request.RequestUri!.AbsoluteUri.ShouldBe("https://container.googleapis.com/v1/projects/proj-1/locations/europe-west1-b/clusters/a%2Fb%3Fc");
    }

    [Fact]
    public async Task ContainerApi_WithoutTrailingSlash_IsTheSameEndpoint()
    {
        var google = Google(HttpStatusCode.OK, Cluster());

        await GetAsync(google, With("--container-api=http://127.0.0.1:8080"));

        google.Requests[1].Request.RequestUri!.ToString().ShouldBe("http://127.0.0.1:8080/v1/projects/proj-1/locations/europe-west1-b/clusters/gke-1");
    }

    // === Endpoints: gcloud's own choice and checks ===

    [Fact]
    public async Task InternalIp_UsesThePrivateEndpoint_OfAPrivateCluster()
    {
        var cluster = await GetAsync(Google(HttpStatusCode.OK, Cluster(privateCluster: true, privateEndpoint: "10.0.0.2")), With("--internal-ip"));

        Server(cluster).ShouldBe("https://10.0.0.2");
    }

    [Fact]
    public async Task PublicEndpoint_OfAPrivateCluster_WithoutInternalIp()
    {
        var cluster = await GetAsync(Google(HttpStatusCode.OK, Cluster(privateCluster: true, privateEndpoint: "10.0.0.2")));

        Server(cluster).ShouldBe("https://34.78.1.2");
    }

    public static IEnumerable<object[]> EndpointFailures() => new[]
    {
        new object[] { Cluster(), true, "GKE cluster 'gke-1' in project 'proj-1', location 'europe-west1-b' is not a private cluster, but the target uses the cluster's internal IP. Turn off 'Use cluster internal IP' on the target." },
        new object[] { Cluster(privateCluster: true), true, "GKE cluster 'gke-1' in project 'proj-1', location 'europe-west1-b' has no private endpoint (status RUNNING). If the cluster is still being created, wait until it is RUNNING." },
        new object[] { Cluster(endpoint: null, status: "PROVISIONING"), false, "GKE cluster 'gke-1' in project 'proj-1', location 'europe-west1-b' has no endpoint (status PROVISIONING). If the cluster is still being created, wait until it is RUNNING." },
        new object[] { Cluster(ca: null), false, "GKE cluster 'gke-1' in project 'proj-1', location 'europe-west1-b' has no cluster CA certificate (masterAuth.clusterCaCertificate), so kubectl could not verify it." },
        new object[] { Cluster(ca: "not base64!"), false, "the Kubernetes Engine API answered with a cluster CA certificate for GKE cluster 'gke-1' in project 'proj-1', location 'europe-west1-b' that is not base64." }
    };

    [Theory]
    [MemberData(nameof(EndpointFailures))]
    public async Task ClusterWithoutTheEndpointOrCa_TheTargetNeeds_FailsSayingWhy(string clusterJson, bool internalIp, string expected)
    {
        var failure = await Should.ThrowAsync<KubeCredentialException>(() => GetAsync(Google(HttpStatusCode.OK, clusterJson), internalIp ? With("--internal-ip") : null));

        failure.Message.ShouldBe(expected);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DnsEndpointOnlyCluster_IsLeftToGcloud_NothingWritten(bool internalIp)
    {
        var cluster = await GetAsync(Google(HttpStatusCode.OK, Cluster(endpoint: null, ipEndpoints: false)), internalIp ? With("--internal-ip") : null);

        cluster.ShouldBe(new KubeClusterConfig("dns-endpoint", null));
    }

    [Fact]
    public async Task IpEndpointsExplicitlyEnabled_IsSignedInNatively()
    {
        var cluster = await GetAsync(Google(HttpStatusCode.OK, Cluster(ipEndpoints: true)));

        cluster.SignIn.ShouldBe("google-oauth");
        Server(cluster).ShouldBe("https://34.78.1.2");
    }

    // === Refusals ===

    public static IEnumerable<object[]> ApiRefusals() => new[]
    {
        new object[] { HttpStatusCode.NotFound, ApiError(404, "NOT_FOUND", "Not found: projects/proj-1/locations/europe-west1-b/clusters/gke-1."), "GKE cluster 'gke-1' in project 'proj-1', location 'europe-west1-b' was not found: NOT_FOUND — fix the GKE cluster name, project, zone or region on the target. (Kubernetes Engine API said: NOT_FOUND: Not found: projects/proj-1/locations/europe-west1-b/clusters/gke-1.)" },
        new object[] { HttpStatusCode.Forbidden, ApiError(403, "PERMISSION_DENIED", "Kubernetes Engine API has not been used in project 1 before or it is disabled.", "SERVICE_DISABLED"), "The Kubernetes Engine API is not enabled in project 'proj-1': SERVICE_DISABLED — enable container.googleapis.com in the project, or fix the GKE project on the target. (Kubernetes Engine API said: PERMISSION_DENIED: Kubernetes Engine API has not been used in project 1 before or it is disabled.)" },
        new object[] { HttpStatusCode.Forbidden, ApiError(403, "PERMISSION_DENIED", "Required \"container.clusters.get\" permission(s) for \"projects/proj-1/locations/europe-west1-b/clusters/gke-1\".", "IAM_PERMISSION_DENIED"), $"Google refused service account {GcpGkeCredentialProviderTests.Email} access to GKE cluster 'gke-1' in project 'proj-1', location 'europe-west1-b': PERMISSION_DENIED — give it a role with container.clusters.get on the project, such as 'Kubernetes Engine Cluster Viewer' (roles/container.clusterViewer), or fix the GKE project on the target. (Kubernetes Engine API said: PERMISSION_DENIED: Required \"container.clusters.get\" permission(s) for \"projects/proj-1/locations/europe-west1-b/clusters/gke-1\".)" },
        new object[] { HttpStatusCode.Unauthorized, ApiError(401, "UNAUTHENTICATED", "Request had invalid authentication credentials."), $"The Kubernetes Engine API did not accept the access token of service account {GcpGkeCredentialProviderTests.Email}: UNAUTHENTICATED. (Kubernetes Engine API said: UNAUTHENTICATED: Request had invalid authentication credentials.)" },
        new object[] { HttpStatusCode.BadGateway, "<html>bad gateway</html>", "The Kubernetes Engine API refused to describe GKE cluster 'gke-1' in project 'proj-1', location 'europe-west1-b': HTTP 502. (Kubernetes Engine API said: HTTP 502: <html>bad gateway</html>)" },
        new object[] { HttpStatusCode.OK, "[]", "The Kubernetes Engine API refused to describe GKE cluster 'gke-1' in project 'proj-1', location 'europe-west1-b': InvalidResponse. (Kubernetes Engine API said: InvalidResponse: the Kubernetes Engine API answered with a cluster that is not a JSON object.)" }
    };

    [Theory]
    [MemberData(nameof(ApiRefusals))]
    public async Task ApiRefusal_NamesTheFieldOrPermissionToFix(HttpStatusCode status, string body, string expected)
    {
        var failure = await Should.ThrowAsync<KubeCredentialException>(() => GetAsync(Google(status, body)));

        failure.Message.ShouldBe(expected);
    }

    [Fact]
    public async Task SignInRefused_TheApiIsNeverCalled()
    {
        var google = new FakeAws().Respond(HttpStatusCode.BadRequest, """{"error":"invalid_grant","error_description":"Invalid JWT Signature."}""");

        var failure = await Should.ThrowAsync<KubeCredentialException>(() => GetAsync(google));

        failure.Message.ShouldStartWith("Google rejected the key's signature: invalid_grant");
        google.Requests.Count.ShouldBe(1);
    }

    [Fact]
    public async Task ApiUnreachable_SaysCheckTheNetwork()
    {
        var google = new FakeAws().Respond(HttpStatusCode.OK, GcpGkeCredentialProviderTests.TokenResponse).Unreachable("No route to host");

        var failure = await Should.ThrowAsync<KubeCredentialException>(() => GetAsync(google));

        failure.Message.ShouldBe("Squid could not reach the Kubernetes Engine API at https://container.googleapis.com/v1/projects/proj-1/locations/europe-west1-b/clusters/gke-1 while describing GKE cluster 'gke-1' in project 'proj-1', location 'europe-west1-b': No route to host. Check that the Squid server can reach Google Cloud (proxy, firewall, DNS).");
    }

    // === Malformed arguments ===

    [Theory]
    [InlineData("--container-api", "--container-api is required.")]
    [InlineData("--project", "--project is required.")]
    [InlineData("--location", "--location is required.")]
    [InlineData("--cluster-name", "--cluster-name is required.")]
    [InlineData("--exec-command", "--exec-command is required.")]
    public async Task MissingOption_FailsBeforeCallingGoogle(string missing, string expected)
    {
        var google = new FakeAws();

        var failure = await Should.ThrowAsync<KubeCredentialException>(() => GetAsync(google, ClusterArgs.Where(a => !a.StartsWith(missing + "=")).ToArray()));

        failure.Message.ShouldBe(expected);
        google.Requests.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("--container-api=container.googleapis.com")]
    [InlineData("--container-api=ftp://container.googleapis.com/")]
    public async Task ContainerApiThatIsNotAnHttpsUrl_Fails(string option)
    {
        var failure = await Should.ThrowAsync<KubeCredentialException>(() => GetAsync(new FakeAws(), With(option)));

        failure.Message.ShouldBe($"--container-api must be an absolute https URL, not '{option["--container-api=".Length..]}'.");
    }

    [Fact]
    public async Task WithoutTheCredentialFile_Fails_TheKubeconfigWouldNameNone()
    {
        var keyOnly = new Dictionary<string, string> { [GoogleServiceAccount.KeyVariable] = GcpGkeCredentialProviderTests.KeyJson(_rsa) };

        var failure = await Should.ThrowAsync<KubeCredentialException>(() => GetAsync(new FakeAws(), env: keyOnly));

        failure.Message.ShouldBe("SQUID_KUBE_CREDENTIAL_FILE is not set: kube-cluster names the credential file in the kubeconfig it writes.");
    }

    // === The command ===

    private sealed record Run(int ExitCode, string Stdout, string Stderr);

    private async Task<Run> CommandAsync(FakeAws google, params string[] args)
    {
        var (stdout, stderr) = (new StringWriter(), new StringWriter());
        var handler = new KubeClusterCliCommandHandler(KubeCredentialProviders.Clusters(google.Client(), new FixedClock(Now)), stdout, stderr, () => Env);

        var exit = await handler.ExecuteAsync(args, CancellationToken.None);

        return new Run(exit, stdout.ToString(), stderr.ToString());
    }

    private string KubeconfigPath => Path.Combine(_dir, "kubeconfig");

    [Fact]
    public async Task Command_WritesAnOwnerOnlyKubeconfig_AndPrintsTheSignIn()
    {
        var run = await CommandAsync(Google(HttpStatusCode.OK, Cluster()), ClusterArgs.Prepend("kube-cluster").Append($"--kubeconfig={KubeconfigPath}").ToArray());

        run.ExitCode.ShouldBe(0, run.Stderr);
        run.Stdout.ShouldBe("google-oauth" + Environment.NewLine);
        Scalar(Yaml(await File.ReadAllTextAsync(KubeconfigPath)), "current-context").ShouldBe("gke_proj-1_europe-west1-b_gke-1");

        if (!OperatingSystem.IsWindows()) File.GetUnixFileMode(KubeconfigPath).ShouldBe(UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    [Fact]
    public async Task Command_DnsEndpointOnly_WritesNothing_AndPrintsTheSignIn()
    {
        await File.WriteAllTextAsync(KubeconfigPath, "untouched");

        var run = await CommandAsync(Google(HttpStatusCode.OK, Cluster(endpoint: null, ipEndpoints: false)), ClusterArgs.Prepend("kube-cluster").Append($"--kubeconfig={KubeconfigPath}").ToArray());

        run.ExitCode.ShouldBe(0, run.Stderr);
        run.Stdout.ShouldBe("dns-endpoint" + Environment.NewLine);
        (await File.ReadAllTextAsync(KubeconfigPath)).ShouldBe("untouched");
    }

    [Fact]
    public async Task Command_Failure_PrintsOneDiagnosisLine_AndWritesNothing()
    {
        var run = await CommandAsync(Google(HttpStatusCode.NotFound, ApiError(404, "NOT_FOUND", "Not found.")), ClusterArgs.Prepend("kube-cluster").Append($"--kubeconfig={KubeconfigPath}").ToArray());

        run.ExitCode.ShouldBe(1);
        run.Stdout.ShouldBeEmpty();
        run.Stderr.TrimEnd().ShouldBe("DIAGNOSIS: Squid's gcp-gke plugin could not get the cluster's kubeconfig: GKE cluster 'gke-1' in project 'proj-1', location 'europe-west1-b' was not found: NOT_FOUND — fix the GKE cluster name, project, zone or region on the target. (Kubernetes Engine API said: NOT_FOUND: Not found.)");
        File.Exists(KubeconfigPath).ShouldBeFalse();
    }

    // === Helpers ===

    private static string Server(KubeClusterConfig cluster) => Scalar((YamlMappingNode)((YamlMappingNode)Sequence(Yaml(cluster.Kubeconfig), "clusters").Single()).Children[new YamlScalarNode("cluster")], "server");

    private static YamlMappingNode Yaml(string text)
    {
        var stream = new YamlStream();
        stream.Load(new StringReader(text));

        return (YamlMappingNode)stream.Documents.Single().RootNode;
    }

    private static string Scalar(YamlMappingNode node, string key) => ((YamlScalarNode)node.Children[new YamlScalarNode(key)]).Value;

    private static IList<YamlNode> Sequence(YamlMappingNode node, string key) => ((YamlSequenceNode)node.Children[new YamlScalarNode(key)]).Children;
}
