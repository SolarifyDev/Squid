using System.Net;
using System.Text.Json;
using Squid.Calamari.Host;
using Squid.Calamari.Kubernetes.Credentials;
using Squid.Calamari.Kubernetes.Credentials.Providers.AwsEks;

namespace Squid.Calamari.Tests.Calamari.Kubernetes.Credentials;

/// <summary>
/// <c>squid-calamari kube-credential</c> / <c>kube-diagnose</c> as kubectl and the kubectl-context script call them:
/// argv + environment in, ExecCredential (or the cloud's answer) on stdout, one precise line on stderr when it fails.
/// </summary>
public class KubeCredentialCommandTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 29, 10, 0, 0, TimeSpan.Zero);

    private static readonly Dictionary<string, string> StaticKey = new() { ["AWS_ACCESS_KEY_ID"] = "AKIASTATIC", ["AWS_SECRET_ACCESS_KEY"] = "static-secret" };

    private static readonly string[] EksArgs = { "--provider=aws-eks", "--cluster-name=prod", "--region=us-east-1" };

    private sealed record Run(int ExitCode, string Stdout, string Stderr);

    private static async Task<Run> CredentialAsync(FakeAws aws, Dictionary<string, string> env, params string[] args)
    {
        var (stdout, stderr) = (new StringWriter(), new StringWriter());
        var handler = new KubeCredentialCliCommandHandler(KubeCredentialProviders.Credentials(aws.Client(), new FixedClock(Now)), stdout, stderr, () => env);

        var exit = await handler.ExecuteAsync(args, CancellationToken.None);

        return new Run(exit, stdout.ToString(), stderr.ToString());
    }

    private static Task<Run> DiagnoseAsync(FakeAws aws, string query) => DiagnoseAsync(aws, query, "us-east-1");

    private static async Task<Run> DiagnoseAsync(FakeAws aws, string query, string region, string extraArg = null, Dictionary<string, string> env = null)
    {
        var (stdout, stderr) = (new StringWriter(), new StringWriter());
        var handler = new KubeDiagnoseCliCommandHandler(KubeCredentialProviders.Diagnostics(aws.Client(), new FixedClock(Now)), stdout, stderr, () => env ?? StaticKey);
        var args = new[] { "--provider=aws-eks", "--cluster-name=prod", $"--region={region}", $"--query={query}", extraArg }.Where(a => a != null).ToArray();

        var exit = await handler.ExecuteAsync(args, CancellationToken.None);

        return new Run(exit, stdout.ToString(), stderr.ToString());
    }

    // === kube-credential ===

    [Fact]
    public async Task Credential_PrintsAnExecCredential_kubectlCanRead()
    {
        var run = await CredentialAsync(new FakeAws(), StaticKey, EksArgs);

        run.ExitCode.ShouldBe(0, run.Stderr);
        run.Stderr.ShouldBeEmpty();

        var json = JsonDocument.Parse(run.Stdout).RootElement;
        json.GetProperty("kind").GetString().ShouldBe("ExecCredential");
        json.GetProperty("apiVersion").GetString().ShouldBe("client.authentication.k8s.io/v1beta1");
        json.GetProperty("spec").EnumerateObject().ShouldBeEmpty();
        json.GetProperty("status").GetProperty("expirationTimestamp").GetString().ShouldBe("2026-11-29T10:14:00Z");
        json.GetProperty("status").GetProperty("token").GetString().ShouldBe(AwsEksToken.Create(new("AKIASTATIC", "static-secret"), "prod", "us-east-1", Now).Token);
    }

    [Theory]
    [InlineData("""{"apiVersion":"client.authentication.k8s.io/v1","kind":"ExecCredential","spec":{"interactive":false}}""", "client.authentication.k8s.io/v1")]
    [InlineData("""{"apiVersion":"client.authentication.k8s.io/v1beta1","kind":"ExecCredential","spec":{}}""", "client.authentication.k8s.io/v1beta1")]
    [InlineData("""{"apiVersion":"client.authentication.k8s.io/v1alpha1"}""", "client.authentication.k8s.io/v1beta1")]
    [InlineData("not json", "client.authentication.k8s.io/v1beta1")]
    [InlineData("", "client.authentication.k8s.io/v1beta1")]
    public async Task Credential_AnswersInTheApiVersionKubectlAskedIn(string execInfo, string expected)
    {
        var run = await CredentialAsync(new FakeAws(), new Dictionary<string, string>(StaticKey) { ["KUBERNETES_EXEC_INFO"] = execInfo }, EksArgs);

        JsonDocument.Parse(run.Stdout).RootElement.GetProperty("apiVersion").GetString().ShouldBe(expected);
    }

    [Fact]
    public async Task Credential_AwsRefusal_PrintsOneDiagnosisLine_WithoutSecrets_AndExitsNonZero()
    {
        var aws = new FakeAws().Respond(HttpStatusCode.Forbidden, FakeAws.StsError("AccessDenied", "User: arn:aws:iam::1:user/ci is not authorized to perform: sts:AssumeRole"));

        var run = await CredentialAsync(aws, StaticKey, EksArgs.Append("--assume-role-arn=arn:aws:iam::1:role/deployer").ToArray());

        run.ExitCode.ShouldBe(1);
        run.Stdout.ShouldBeEmpty();
        run.Stderr.TrimEnd().ShouldBe("DIAGNOSIS: Squid's aws-eks credential plugin could not get a Kubernetes token: AWS refused to let these credentials assume the role: AccessDenied — check the role ARN, its trust policy and the external id. (while assuming role arn:aws:iam::1:role/deployer; An error occurred (AccessDenied) when calling the AssumeRole operation: User: arn:aws:iam::1:user/ci is not authorized to perform: sts:AssumeRole)");
        (run.Stdout + run.Stderr).ShouldNotContain("static-secret");
    }

    [Theory]
    [InlineData(new[] { "--cluster-name=prod" }, "DIAGNOSIS: Squid's  credential plugin could not get a Kubernetes token: --provider is required. Known providers: aws-eks, azure-aks, gcp-gke.")]
    [InlineData(new[] { "--provider=oci-oke" }, "DIAGNOSIS: Squid's oci-oke credential plugin could not get a Kubernetes token: Unknown credential provider 'oci-oke'. Known providers: aws-eks, azure-aks, gcp-gke.")]
    public async Task Credential_ProviderIsResolvedByName(string[] args, string expected)
    {
        var run = await CredentialAsync(new FakeAws(), StaticKey, args);

        run.ExitCode.ShouldBe(1);
        run.Stderr.TrimEnd().ShouldBe(expected);
    }

    [Fact]
    public void DefaultRegistry_RegistersTheKubeCommands()
    {
        var registry = CalamariCommandRegistryFactory.CreateDefault();

        registry.TryGet("kube-credential", out var credential).ShouldBeTrue();
        credential.ShouldBeOfType<KubeCredentialCliCommandHandler>();
        registry.TryGet("kube-diagnose", out var diagnose).ShouldBeTrue();
        diagnose.ShouldBeOfType<KubeDiagnoseCliCommandHandler>();
    }

    // === kube-diagnose: the same answers and errors `aws sts get-caller-identity` / `aws eks describe-cluster` print ===

    [Fact]
    public async Task Diagnose_CallerArn_IsWhatGetCallerIdentityReturns_SignedWithTheKey()
    {
        var aws = new FakeAws().Respond(HttpStatusCode.OK, FakeAws.CallerIdentity("arn:aws:iam::111122223333:user/ci"));

        var run = await DiagnoseAsync(aws, AwsEksDiagnostics.CallerArn);

        run.ExitCode.ShouldBe(0, run.Stderr);
        run.Stdout.TrimEnd().ShouldBe("arn:aws:iam::111122223333:user/ci");
        aws.Requests.Single().Body.ShouldBe("Action=GetCallerIdentity&Version=2011-06-15");
        FakeAws.Authorization(aws.Requests.Single().Request).ShouldStartWith("AWS4-HMAC-SHA256 Credential=AKIASTATIC/20261129/us-east-1/sts/aws4_request");
    }

    [Fact]
    public async Task Diagnose_CallerArn_Rejected_PrintsTheAwsCliErrorLine()
    {
        var aws = new FakeAws().Respond(HttpStatusCode.Forbidden, FakeAws.StsError("InvalidClientTokenId", "The security token included in the request is invalid."));

        var run = await DiagnoseAsync(aws, AwsEksDiagnostics.CallerArn);

        run.ExitCode.ShouldNotBe(0);
        run.Stderr.TrimEnd().ShouldBe("An error occurred (InvalidClientTokenId) when calling the GetCallerIdentity operation: The security token included in the request is invalid.");
    }

    [Fact]
    public async Task Diagnose_ClusterEndpoint_IsWhatDescribeClusterReturns_FromASignedGet()
    {
        var aws = new FakeAws().Respond(HttpStatusCode.OK, """{"cluster":{"name":"prod","endpoint":"https://ABC.gr7.us-east-1.eks.amazonaws.com","status":"ACTIVE"}}""");

        var run = await DiagnoseAsync(aws, AwsEksDiagnostics.ClusterEndpoint);

        run.Stdout.TrimEnd().ShouldBe("https://ABC.gr7.us-east-1.eks.amazonaws.com");
        var request = aws.Requests.Single().Request;
        request.Method.Method.ShouldBe("GET");
        request.RequestUri.ToString().ShouldBe("https://eks.us-east-1.amazonaws.com/clusters/prod");
        FakeAws.Authorization(request).ShouldStartWith("AWS4-HMAC-SHA256 Credential=AKIASTATIC/20261129/us-east-1/eks/aws4_request, SignedHeaders=host;x-amz-date,");
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, "ResourceNotFoundException:http://internal.amazon.com/coral/com.amazonaws.eks/", """{"message":"No cluster found for name: prod."}""", "An error occurred (ResourceNotFoundException) when calling the DescribeCluster operation: No cluster found for name: prod.")]
    [InlineData(HttpStatusCode.Forbidden, "AccessDeniedException", """{"Message":"User is not authorized to perform: eks:DescribeCluster"}""", "An error occurred (AccessDeniedException) when calling the DescribeCluster operation: User is not authorized to perform: eks:DescribeCluster")]
    public async Task Diagnose_ClusterEndpoint_Refused_PrintsTheAwsCliErrorLine(HttpStatusCode status, string errorType, string body, string expected)
    {
        var aws = new FakeAws().Respond(status, body, ("x-amzn-ErrorType", errorType));

        var run = await DiagnoseAsync(aws, AwsEksDiagnostics.ClusterEndpoint);

        run.ExitCode.ShouldNotBe(0);
        run.Stderr.TrimEnd().ShouldBe(expected);
    }

    [Fact]
    public async Task Diagnose_AwsUnreachable_SaysCouldNotConnect()
    {
        var run = await DiagnoseAsync(new FakeAws().Unreachable("Connection refused (sts.us-east-1.amazonaws.com:443)"), AwsEksDiagnostics.CallerArn);

        run.ExitCode.ShouldNotBe(0);
        run.Stderr.TrimEnd().ShouldBe("Could not connect to AWS: Connection refused (sts.us-east-1.amazonaws.com:443)");
    }

    [Fact]
    public async Task Diagnose_UnknownQuery_IsRefusedBeforeCallingAws()
    {
        var aws = new FakeAws();

        var run = await DiagnoseAsync(aws, "whoami");

        run.Stderr.TrimEnd().ShouldBe("Unknown query 'whoami' for aws-eks. Known queries: caller-arn, cluster-endpoint, partition-caller-arn.");
        aws.Requests.ShouldBeEmpty();
    }

    // === kube-diagnose partition-caller-arn: the same question, asked of the partition's default STS ===

    [Theory]
    [InlineData("ap-east-1", "https://sts.us-east-1.amazonaws.com/", "us-east-1")]
    [InlineData("us-east-1", "https://sts.us-east-1.amazonaws.com/", "us-east-1")]
    [InlineData("cn-northwest-1", "https://sts.cn-north-1.amazonaws.com.cn/", "cn-north-1")]
    [InlineData("us-gov-east-1", "https://sts.us-gov-west-1.amazonaws.com/", "us-gov-west-1")]
    public async Task Diagnose_PartitionCallerArn_AsksThePartitionsDefaultSts_SignedForItsRegion(string region, string expectedUri, string signingRegion)
    {
        var aws = new FakeAws().Respond(HttpStatusCode.OK, FakeAws.CallerIdentity("arn:aws:iam::123456789012:user/hk"));

        var run = await DiagnoseAsync(aws, AwsEksDiagnostics.PartitionCallerArn, region);

        run.ExitCode.ShouldBe(0, run.Stderr);
        run.Stdout.TrimEnd().ShouldBe("arn:aws:iam::123456789012:user/hk");
        aws.Requests.Single().Request.RequestUri.ToString().ShouldBe(expectedUri);
        FakeAws.Authorization(aws.Requests.Single().Request).ShouldStartWith($"AWS4-HMAC-SHA256 Credential=AKIASTATIC/20261129/{signingRegion}/sts/aws4_request");
    }

    [Fact]
    public async Task Diagnose_CallerArn_InAnOptInRegion_AsksThatRegionsSts()
    {
        var aws = new FakeAws().Respond(HttpStatusCode.Forbidden, FakeAws.StsError("InvalidClientTokenId", "The security token included in the request is invalid."));

        var run = await DiagnoseAsync(aws, AwsEksDiagnostics.CallerArn, "ap-east-1");

        run.Stderr.TrimEnd().ShouldBe("An error occurred (InvalidClientTokenId) when calling the GetCallerIdentity operation: The security token included in the request is invalid.");
        aws.Requests.Single().Request.RequestUri.ToString().ShouldBe("https://sts.ap-east-1.amazonaws.com/");
    }

    [Fact]
    public async Task Diagnose_PartitionCallerArn_Rejected_PrintsTheAwsCliErrorLine()
    {
        var aws = new FakeAws().Respond(HttpStatusCode.Forbidden, FakeAws.StsError("InvalidClientTokenId", "The security token included in the request is invalid."));

        var run = await DiagnoseAsync(aws, AwsEksDiagnostics.PartitionCallerArn, "ap-east-1");

        run.ExitCode.ShouldNotBe(0);
        run.Stderr.TrimEnd().ShouldBe("An error occurred (InvalidClientTokenId) when calling the GetCallerIdentity operation: The security token included in the request is invalid.");
    }

    // The role chain is assumed at the same STS, so the whole question goes to the partition.
    [Fact]
    public async Task Diagnose_PartitionCallerArn_WithARoleChain_AssumesItAtThePartitionsSts()
    {
        var aws = new FakeAws()
            .Respond(HttpStatusCode.OK, FakeAws.AssumedRole("AssumeRole", "ASIAROLE", "role-secret", "role-session", "arn:aws:sts::123456789012:assumed-role/deployer/squid-deploy"))
            .Respond(HttpStatusCode.OK, FakeAws.CallerIdentity("arn:aws:sts::123456789012:assumed-role/deployer/squid-deploy"));

        var run = await DiagnoseAsync(aws, AwsEksDiagnostics.PartitionCallerArn, "ap-east-1", "--assume-role-arn=arn:aws:iam::123456789012:role/deployer");

        run.ExitCode.ShouldBe(0, run.Stderr);
        aws.Requests.Select(r => r.Request.RequestUri.ToString()).ShouldBe(new[] { "https://sts.us-east-1.amazonaws.com/", "https://sts.us-east-1.amazonaws.com/" });
        FakeAws.Authorization(aws.Requests[1].Request).ShouldStartWith("AWS4-HMAC-SHA256 Credential=ASIAROLE/20261129/us-east-1/sts/aws4_request");
    }

    // === A temporary key without its session token is refused before anything is signed or sent ===

    [Theory]
    [InlineData("kube-credential")]
    [InlineData("kube-diagnose")]
    public async Task TemporaryKeyWithoutSessionToken_IsRefused_BeforeCallingAws(string command)
    {
        var aws = new FakeAws();
        var env = new Dictionary<string, string> { ["AWS_ACCESS_KEY_ID"] = "ASIAQWERTYUIOP12WXYZ", ["AWS_SECRET_ACCESS_KEY"] = "temp-secret" };

        var run = command == "kube-credential" ? await CredentialAsync(aws, env, EksArgs) : await DiagnoseAsync(aws, AwsEksDiagnostics.CallerArn, "us-east-1", env: env);

        run.ExitCode.ShouldNotBe(0);
        run.Stdout.ShouldBeEmpty();
        run.Stderr.ShouldContain("the Access Key ID of the account is a temporary key (ASIA, ****WXYZ), which AWS accepts only with the session token issued with it, and Squid stores no session token.");
        run.Stderr.ShouldNotContain("temp-secret");
        run.Stderr.ShouldNotContain("ASIAQWERTYUIOP12WXYZ");
        aws.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task TemporaryKeyWithItsSessionToken_SignsAsBefore()
    {
        var env = new Dictionary<string, string> { ["AWS_ACCESS_KEY_ID"] = "ASIAQWERTYUIOP12WXYZ", ["AWS_SECRET_ACCESS_KEY"] = "temp-secret", ["AWS_SESSION_TOKEN"] = "the-session" };

        var run = await CredentialAsync(new FakeAws(), env, EksArgs);

        run.ExitCode.ShouldBe(0, run.Stderr);
        JsonDocument.Parse(run.Stdout).RootElement.GetProperty("status").GetProperty("token").GetString().ShouldBe(AwsEksToken.Create(new("ASIAQWERTYUIOP12WXYZ", "temp-secret", "the-session"), "prod", "us-east-1", Now).Token);
    }
}
