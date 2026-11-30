using System.Net;
using System.Text;
using System.Web;
using Squid.Calamari.Kubernetes.Credentials;
using Squid.Calamari.Kubernetes.Credentials.Providers.AwsEks;

namespace Squid.Calamari.Tests.Calamari.Kubernetes.Credentials;

/// <summary>
/// Where the plugin's inputs come from: the credential file the kubectl-context script writes (secrets never in argv or the
/// kubeconfig), the AWS endpoint variables the AWS CLI honours, and isolation between concurrent requests.
/// </summary>
public class KubeCredentialInputsTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 29, 10, 0, 0, TimeSpan.Zero);

    private static string WriteCredentialFile(params (string Name, string Value)[] entries)
    {
        var path = Path.GetTempFileName();
        File.WriteAllLines(path, entries.Select(e => $"{e.Name}={Convert.ToBase64String(Encoding.UTF8.GetBytes(e.Value))}"));

        return path;
    }

    [Fact]
    public void CredentialFile_EntriesAreDecoded_AndOverrideTheEnvironment()
    {
        var file = WriteCredentialFile(("AWS_ACCESS_KEY_ID", "AKIAFROMFILE"), ("AWS_SECRET_ACCESS_KEY", "secret/with+symbols=\nand a newline"));

        try
        {
            var request = KubeCredentialRequest.Parse(new[] { "--provider=aws-eks" }, new Dictionary<string, string> { ["SQUID_KUBE_CREDENTIAL_FILE"] = file, ["AWS_ACCESS_KEY_ID"] = "AKIAAMBIENT", ["HTTPS_PROXY"] = "http://proxy:3128" });

            request.Env("AWS_ACCESS_KEY_ID").ShouldBe("AKIAFROMFILE");
            request.Env("AWS_SECRET_ACCESS_KEY").ShouldBe("secret/with+symbols=\nand a newline");
            request.Env("HTTPS_PROXY").ShouldBe("http://proxy:3128");
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public void CredentialFileVariable_NamePinned()
    {
        // The kubectl-context templates (sh, ps1) write this name into the kubeconfig; renaming one side breaks EKS auth.
        KubeCredentialRequest.CredentialFileVariable.ShouldBe("SQUID_KUBE_CREDENTIAL_FILE");
    }

    [Fact]
    public async Task CredentialFile_Missing_SaysTheKubeconfigOutlivedItsStep()
    {
        var (stdout, stderr) = (new StringWriter(), new StringWriter());
        var handler = new Squid.Calamari.Host.KubeCredentialCliCommandHandler(KubeCredentialProviders.Credentials(new FakeAws().Client(), new FixedClock(Now)), stdout, stderr, () => new Dictionary<string, string> { ["SQUID_KUBE_CREDENTIAL_FILE"] = "/nonexistent/kube-cred-x" });

        var exit = await handler.ExecuteAsync(new[] { "--provider=aws-eks", "--cluster-name=prod", "--region=us-east-1" }, CancellationToken.None);

        exit.ShouldBe(1);
        stderr.ToString().Trim().ShouldBe("DIAGNOSIS: Squid's aws-eks credential plugin could not get a Kubernetes token: the credential file /nonexistent/kube-cred-x (SQUID_KUBE_CREDENTIAL_FILE) does not exist; it lives in the step's work directory, so the kubeconfig cannot be used after the step.");
    }

    [Fact]
    public void CredentialFile_MalformedValue_IsRefusedWithoutEchoingIt()
    {
        var path = Path.GetTempFileName();
        File.WriteAllText(path, "AWS_SECRET_ACCESS_KEY=not*base64!\n");

        try
        {
            var failure = Should.Throw<KubeCredentialException>(() => KubeCredentialRequest.Parse(Array.Empty<string>(), new Dictionary<string, string> { ["SQUID_KUBE_CREDENTIAL_FILE"] = path }));

            failure.Message.ShouldBe($"the credential file {path} has a malformed value for AWS_SECRET_ACCESS_KEY.");
            failure.Message.ShouldNotContain("not*base64");
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Theory]
    [InlineData(null, null, "https://sts.us-east-1.amazonaws.com/")]
    [InlineData("http://127.0.0.1:4566", null, "http://127.0.0.1:4566/")]
    [InlineData("https://vpce.example/", "https://sts-fips.us-east-1.amazonaws.com", "https://sts-fips.us-east-1.amazonaws.com/")]
    public void Endpoint_ServiceVariableWins_ThenTheGlobalOne_ThenTheRegionalHost(string global, string sts, string expected)
    {
        var env = new Dictionary<string, string>();
        if (global != null) env["AWS_ENDPOINT_URL"] = global;
        if (sts != null) env["AWS_ENDPOINT_URL_STS"] = sts;

        AwsServiceEndpoint.Resolve("sts", "us-east-1", KubeCredentialRequest.Parse(Array.Empty<string>(), env)).ToString().ShouldBe(expected);
    }

    [Fact]
    public async Task EndpointOverride_IsWhereTheRoleIsAssumed_AndWhatTheTokenPresigns_LikeTheAwsCli()
    {
        var aws = new FakeAws().Respond(HttpStatusCode.OK, FakeAws.AssumedRole("AssumeRole", "ASIAROLE", "role-secret", "role-session", "arn:aws:sts::1:assumed-role/r/squid-deploy"));
        var env = new Dictionary<string, string> { ["AWS_ACCESS_KEY_ID"] = "AKIA", ["AWS_SECRET_ACCESS_KEY"] = "s", ["AWS_ENDPOINT_URL_STS"] = "https://sts.vpce.example" };

        var credential = await new AwsEksCredentialProvider(aws.Client(), new FixedClock(Now)).GetAsync(KubeCredentialRequest.Parse(new[] { "--cluster-name=prod", "--region=us-east-1", "--assume-role-arn=arn:aws:iam::1:role/r" }, env), CancellationToken.None);

        aws.Requests.Single().Request.RequestUri.ToString().ShouldBe("https://sts.vpce.example/");
        AwsEksTokenTests.Decode(credential.Token).GetLeftPart(UriPartial.Path).ShouldBe("https://sts.vpce.example/");
    }

    [Fact]
    public async Task ParallelRequests_InOneProcess_EachTokenCarriesItsOwnIdentityAndCluster()
    {
        var provider = new AwsEksCredentialProvider(new FakeAws().Client(), new FixedClock(Now));

        var results = await Task.WhenAll(Enumerable.Range(0, 32).Select(i => Task.Run(() => provider.GetAsync(KubeCredentialRequest.Parse(new[] { $"--cluster-name=cluster-{i}", "--region=us-east-1" }, new Dictionary<string, string> { ["AWS_ACCESS_KEY_ID"] = $"AKIA{i:D4}", ["AWS_SECRET_ACCESS_KEY"] = $"secret-{i}" }), CancellationToken.None))));

        for (var i = 0; i < results.Length; i++)
        {
            var url = AwsEksTokenTests.Decode(results[i].Token);

            HttpUtility.ParseQueryString(url.Query)["X-Amz-Credential"].ShouldStartWith($"AKIA{i:D4}/");
            HttpUtility.ParseQueryString(url.Query)["X-Amz-Signature"].ShouldBe(AwsEksTokenTests.IndependentSignature(url, $"cluster-{i}", $"secret-{i}", "us-east-1"));
        }
    }
}
