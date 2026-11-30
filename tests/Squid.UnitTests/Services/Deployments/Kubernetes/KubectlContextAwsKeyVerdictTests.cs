using System.IO;
using System.Linq;
using Squid.CloudAuth.Aws;
using Squid.Core.Services.Common;
using Squid.Core.Services.DeploymentExecution.Kubernetes;
using Squid.Core.Services.DeploymentExecution.Transport;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Account;
using Squid.Message.Models.Deployments.Machine;
using static Squid.UnitTests.Services.Deployments.Kubernetes.KubectlContextScriptHarness;

namespace Squid.UnitTests.Services.Deployments.Kubernetes;

/// <summary>
/// What the kubectl-context script says when STS refuses an access key, under real bash with stub <c>kubectl</c> and an
/// STS that answers per region (the AWS CLI, or squid-calamari as the token plugin): a secret that does not belong to the
/// key, a key ID AWS does not know, a valid key whose account has not enabled the cluster's opt-in region, and a cross-
/// check that could not complete. Every verdict ends in facts that name the key type, the last four characters of the key
/// ID, the region and the STS endpoint, and none prints the secret or the whole key ID. The texts are compared with
/// <see cref="AwsKeyVerdicts"/>, which the account's Test connection prints, so the two cannot drift.
/// </summary>
[Collection(Squid.UnitTests.Support.KubectlContextScriptCollection.Name)]
public class KubectlContextAwsKeyVerdictTests
{
    private const string Unauthorized = "error: You must be logged in to the server (the server has asked for the client to provide credentials)";
    private const string Identity = "account 'ops' (id 5, AmazonWebServicesAccount)";
    private const string AccessKey = "AKIAIOSFODNN7EXAMPLE";
    private const string Secret = "wJalrXUtnFEMI-K7MDENG-bPxRfiCY";
    private const string InvalidClientTokenId = "An error occurred (InvalidClientTokenId) when calling the GetCallerIdentity operation: The security token included in the request is invalid.";
    private const string SignatureDoesNotMatch = "An error occurred (SignatureDoesNotMatch) when calling the GetCallerIdentity operation: The request signature we calculated does not match the signature you provided.";

    // === a. The secret key does not belong to the access key ===

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SignatureDoesNotMatch_SaysTheSecretDoesNotBelongToTheKey_WithTheFacts(bool native)
    {
        if (OperatingSystem.IsWindows()) return;

        using var run = await RunAsync(native, "us-east-1", ("STUB_STS_ERROR", SignatureDoesNotMatch));

        Verdict(run).ShouldBe($"DIAGNOSIS: AWS rejected the secret key of {Identity}: SignatureDoesNotMatch, so the Secret Access Key does not belong to its access key ID. Enter the secret key issued with that access key, or create a new key pair (access key ****MPLE, a long-term key (AKIA); region us-east-1; STS https://sts.us-east-1.amazonaws.com/).", run.Diagnostics());
        Verdict(run).ShouldBe("DIAGNOSIS: " + AwsKeyVerdicts.SecretDoesNotMatch(new AwsKeyCheck(Identity, AccessKey, "us-east-1", new Uri("https://sts.us-east-1.amazonaws.com/"))));
        StsCalls(run).Length.ShouldBe(1, "a wrong secret needs no cross-check");
        AssertNoSecretOrKeyId(run);
    }

    // === b. InvalidClientTokenId: the partition's default STS tells an unknown key from an opt-in region ===

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InvalidClientTokenId_InAnOptInRegion_ButValidAtThePartition_SaysEnableTheRegion_ForTheKeysAccount(bool native)
    {
        if (OperatingSystem.IsWindows()) return;

        using var run = await RunAsync(native, "ap-east-1", ("STUB_STS_ERROR_ap_east_1", InvalidClientTokenId), ("STUB_ARN_us_east_1", "arn:aws:iam::123456789012:user/hk-deployer"));

        run.ExitCode.ShouldBe(1, run.Diagnostics());
        Verdict(run).ShouldBe($"DIAGNOSIS: AWS STS in region ap-east-1 does not recognize the credentials of {Identity} (InvalidClientTokenId), but the aws partition's STS https://sts.us-east-1.amazonaws.com/ accepts them as arn:aws:iam::123456789012:user/hk-deployer: the key is valid, and region ap-east-1 is not enabled for AWS account 123456789012. Enable the opt-in region ap-east-1 for that account (AWS console: Account, AWS Regions), or use a key of the AWS account that runs the cluster (access key ****MPLE, a long-term key (AKIA); region ap-east-1; STS https://sts.ap-east-1.amazonaws.com/).", run.Diagnostics());
        run.Stderr.ShouldContain("AWS diagnostics: STS in region ap-east-1 does not recognize the credentials; asking the aws partition's STS https://sts.us-east-1.amazonaws.com/...");
        StsCalls(run).ShouldBe(native ? new[] { "caller-arn --region=ap-east-1", "partition-caller-arn --region=ap-east-1" } : new[] { "--region ap-east-1", "--region us-east-1" });
        run.Calls.ShouldNotContain(c => c.StartsWith("aws eks describe-cluster") || c.Contains("--query=cluster-endpoint"));
        KubernetesConnectionFailureClassifier.Classify((run.Stdout + "\n" + run.Stderr).Split('\n')).ShouldBe(Verdict(run)["DIAGNOSIS: ".Length..]);
        AssertNoSecretOrKeyId(run);
    }

    [Theory]
    [InlineData(false, "ap-east-1", "aws", "https://sts.us-east-1.amazonaws.com/", "https://sts.ap-east-1.amazonaws.com/")]
    [InlineData(true, "ap-east-1", "aws", "https://sts.us-east-1.amazonaws.com/", "https://sts.ap-east-1.amazonaws.com/")]
    [InlineData(false, "cn-northwest-1", "aws-cn", "https://sts.cn-north-1.amazonaws.com.cn/", "https://sts.cn-northwest-1.amazonaws.com.cn/")]
    [InlineData(true, "cn-northwest-1", "aws-cn", "https://sts.cn-north-1.amazonaws.com.cn/", "https://sts.cn-northwest-1.amazonaws.com.cn/")]
    [InlineData(true, "us-gov-east-1", "aws-us-gov", "https://sts.us-gov-west-1.amazonaws.com/", "https://sts.us-gov-east-1.amazonaws.com/")]
    public async Task InvalidClientTokenId_AlsoAtThePartition_SaysTheKeyIdIsUnknown_NamingThePartitionChecked(bool native, string region, string partition, string partitionSts, string regionalSts)
    {
        if (OperatingSystem.IsWindows()) return;

        using var run = await RunAsync(native, region, ("STUB_STS_ERROR", InvalidClientTokenId));

        Verdict(run).ShouldBe("DIAGNOSIS: " + AwsKeyVerdicts.UnknownAccessKey(new AwsKeyCheck(Identity, AccessKey, region, new Uri(regionalSts)), partition, new Uri(partitionSts)), run.Diagnostics());
        Verdict(run).ShouldContain($"InvalidClientTokenId, and the {partition} partition's STS {partitionSts} does not know it either.");
        StsCalls(run).Length.ShouldBe(2);
        AssertNoSecretOrKeyId(run);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InvalidClientTokenId_AndThePartitionUnreachable_SaysWhichTwoCausesRemain(bool native)
    {
        if (OperatingSystem.IsWindows()) return;

        using var run = await RunAsync(native, "ap-east-1", ("STUB_STS_ERROR_ap_east_1", InvalidClientTokenId), ("STUB_STS_ERROR_us_east_1", "Could not connect to the endpoint URL: \"https://sts.us-east-1.amazonaws.com/\""));

        Verdict(run).ShouldBe($"DIAGNOSIS: AWS STS in region ap-east-1 does not recognize the credentials of {Identity} (InvalidClientTokenId), and the cross-check with the partition's default STS did not complete (https://sts.us-east-1.amazonaws.com/: Could not connect to the endpoint URL: \"https://sts.us-east-1.amazonaws.com/\"). Either the access key ID is unknown to AWS (deleted, deactivated, mistyped or from another partition) or region ap-east-1 is not enabled for the key's AWS account (access key ****MPLE, a long-term key (AKIA); region ap-east-1; STS https://sts.ap-east-1.amazonaws.com/).", run.Diagnostics());
    }

    // squid-calamari does not sign for ISO partitions, so only the AWS CLI reaches this.
    [Fact]
    public async Task InvalidClientTokenId_InARegionOfAnUnknownPartition_DoesNotGuessAPartition()
    {
        if (OperatingSystem.IsWindows()) return;

        using var run = await RunAsync(false, "us-iso-east-1", ("STUB_STS_ERROR", InvalidClientTokenId));

        Verdict(run).ShouldStartWith($"DIAGNOSIS: AWS STS in region us-iso-east-1 does not recognize the credentials of {Identity} (InvalidClientTokenId), and the cross-check with the partition's default STS did not complete (region us-iso-east-1 is in no AWS partition Squid knows).", Case.Sensitive, run.Diagnostics());
        StsCalls(run).Length.ShouldBe(1);
    }

    // The facts name the STS the server really asks: an endpoint override (VPC endpoint, FIPS) is honoured, as squid-calamari and the AWS CLI do.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Facts_NameTheConfiguredStsEndpoint(bool native)
    {
        if (OperatingSystem.IsWindows()) return;

        using var run = await RunAsync(native, "us-east-1", ("STUB_STS_ERROR", SignatureDoesNotMatch), ("AWS_ENDPOINT_URL_STS", "https://vpce-123.sts.us-east-1.vpce.amazonaws.com"));

        Verdict(run).ShouldEndWith("(access key ****MPLE, a long-term key (AKIA); region us-east-1; STS https://vpce-123.sts.us-east-1.vpce.amazonaws.com/).");
    }

    [Theory]
    [InlineData("AKIAIOSFODNN7EXAMPLE", "access key ****MPLE, a long-term key (AKIA)")]
    [InlineData("AKLAIOSFODNN7EXAMPLE", "access key ****MPLE, not an AWS access key ID (those start with AKIA or ASIA)")]
    [InlineData("abc", "access key ****, not an AWS access key ID (those start with AKIA or ASIA)")]
    public async Task Facts_NameTheKeyType_FromItsPrefix_LikeAwsKeyVerdicts(string accessKey, string expected)
    {
        if (OperatingSystem.IsWindows()) return;

        using var run = await RunAsync(false, "us-east-1", accessKey, ("STUB_STS_ERROR", SignatureDoesNotMatch));

        Verdict(run).ShouldContain($"({expected}; region us-east-1; STS https://sts.us-east-1.amazonaws.com/).", Case.Sensitive, run.Diagnostics());
        AwsKeyVerdicts.Facts(new AwsKeyCheck(Identity, accessKey, "us-east-1", new Uri("https://sts.us-east-1.amazonaws.com/"))).ShouldBe($"{expected}; region us-east-1; STS https://sts.us-east-1.amazonaws.com/");
    }

    // === c. A temporary (ASIA) key without a session token is refused before anything asks AWS ===

    [Theory]
    [InlineData(Template.Context, false, AccountType.AmazonWebServicesAccount)]
    [InlineData(Template.Context, true, AccountType.AmazonWebServicesAccount)]
    [InlineData(Template.Setup, false, AccountType.AmazonWebServicesAccount)]
    [InlineData(Template.Setup, true, AccountType.AmazonWebServicesRoleAccount)]
    [InlineData(Template.Context, false, AccountType.AmazonWebServicesRoleAccount)]
    public async Task TemporaryKey_WithoutSessionToken_FailsBeforeCallingAws_SayingItNeedsASessionToken(Template template, bool native, AccountType accountType)
    {
        if (OperatingSystem.IsWindows()) return;

        using var run = new KubectlContextScriptHarness();
        var plugin = native ? run.InstallStubCredentialPlugin() : null;
        object credentials = accountType == AccountType.AmazonWebServicesAccount ? new AwsCredentials { AccessKey = "ASIAQWERTYUIOP12WXYZ", SecretKey = Secret } : new AwsRoleCredentials { AccessKey = "ASIAQWERTYUIOP12WXYZ", SecretKey = Secret, RoleArn = "arn:aws:iam::1:role/r" };

        await run.RunAsync(Render(template, Context(accountType, credentials, Endpoint(providerType: KubernetesApiEndpointProviderType.AwsEks, providerConfig: new KubernetesApiAwsEksConfig { ClusterName = "prod", Region = "us-east-1" })), credentialPlugin: plugin));

        run.ExitCode.ShouldBe(1, run.Diagnostics());
        run.Stderr.Trim().ShouldBe($"ERROR: Cannot connect to Kubernetes target 'prod-eks': {AwsKeyVerdicts.TemporaryKeyWithoutSessionToken($"account 'ops' (id 5, {accountType})", "ASIAQWERTYUIOP12WXYZ")}", run.Diagnostics());
        run.Stderr.ShouldContain("is a temporary key (ASIA, ****WXYZ), which AWS accepts only with the session token issued with it");
        run.Calls.ShouldNotContain(c => c.StartsWith("aws ") || c.StartsWith("squid-calamari") || c.StartsWith("kubectl config set-credentials"));
        Directory.GetFiles(run.WorkDirectory, "cred-aws-*").ShouldBeEmpty("nothing holding the secret is written before the check");
        (run.Stdout + run.Stderr).ShouldNotContain(Secret);
        (run.Stdout + run.Stderr).ShouldNotContain("ASIAQWERTYUIOP12WXYZ");
    }

    // === The templates carry AwsKeyVerdicts' texts (pwsh is not on every dev host, so the PowerShell one is pinned by source) ===

    [Theory]
    [InlineData("KubectlContext.sh")]
    [InlineData("KubectlContextSetup.sh")]
    public void BashTemplates_TemporaryKeyText_IsAwsKeyVerdicts(string template)
    {
        var expected = AwsKeyVerdicts.TemporaryKeyWithoutSessionToken("$AUTH_IDENTITY", "ASIA@@@@").Replace("****@@@@", "****$AWS_KEY_SUFFIX", StringComparison.Ordinal);

        UtilService.GetEmbeddedScriptContent(template).ShouldContain($"case \"$AWS_STATIC_ACCESS_KEY\" in ASIA*) AWS_KEY_SUFFIX=\"${{AWS_STATIC_ACCESS_KEY: -4}}\"; fail_connect \"{expected}\" ;; esac");
    }

    [Fact]
    public void PowerShellTemplate_TemporaryKeyText_IsAwsKeyVerdicts_AndMirrorsBash()
    {
        var expected = AwsKeyVerdicts.TemporaryKeyWithoutSessionToken("$AUTH_IDENTITY", "ASIA@@@@").Replace("****@@@@", "****$AWS_KEY_SUFFIX", StringComparison.Ordinal);

        UtilService.GetEmbeddedScriptContent("KubectlContext.ps1").Replace("\r\n", "\n").ShouldContain($"Require-Input $accessKey \"the Access Key ID of $AUTH_IDENTITY is empty. Edit the AWS account and enter the access key ID.\"\n        # A temporary key is valid only with its session token, which an AWS account does not store (AwsKeyVerdicts).\n        if ($accessKey -clike \"ASIA*\") {{ $AWS_KEY_SUFFIX = $accessKey.Substring($accessKey.Length - 4); Fail-Connect \"{expected}\" }}\n        $script:credFile =", customMessage: "drift detected — KubectlContext.ps1 must refuse a temporary key like KubectlContext.sh, before writing the credential file");
    }

    [Fact]
    public void ContextTemplate_SecretAndUnknownKeyTexts_AreAwsKeyVerdicts()
    {
        var script = UtilService.GetEmbeddedScriptContent("KubectlContext.sh");
        var check = new AwsKeyCheck("$AUTH_IDENTITY", null, "$AWS_REGION", new Uri("https://sts.placeholder/"));

        script.ShouldContain("echo \"DIAGNOSIS: " + AwsKeyVerdicts.SecretDoesNotMatch(check).Replace("(region $AWS_REGION; STS https://sts.placeholder/)", "($facts)", StringComparison.Ordinal) + "\" >&2");
        script.ShouldContain("echo \"DIAGNOSIS: " + AwsKeyVerdicts.UnknownAccessKey(check, "$partition", new Uri("https://sts.placeholder/")).Replace("https://sts.placeholder/ does not know", "$default_sts does not know", StringComparison.Ordinal).Replace("(region $AWS_REGION; STS https://sts.placeholder/)", "($facts)", StringComparison.Ordinal) + "\" >&2");
    }

    // === helpers ===

    private static Task<KubectlContextScriptHarness> RunAsync(bool native, string region, params (string Key, string Value)[] stubs) => RunAsync(native, region, AccessKey, stubs);

    /// <param name="native">The server ships squid-calamari: it signs the token and answers the diagnostics, and no AWS CLI is installed.</param>
    private static async Task<KubectlContextScriptHarness> RunAsync(bool native, string region, string accessKey, params (string Key, string Value)[] stubs)
    {
        var run = new KubectlContextScriptHarness();
        var plugin = native ? run.InstallStubCredentialPlugin() : null;

        if (native) run.HideTool("aws");
        run.SetEnv("STUB_API_ERROR", Unauthorized);

        foreach (var (key, value) in stubs)
            run.SetEnv(key, value);

        var endpoint = Endpoint(providerType: KubernetesApiEndpointProviderType.AwsEks, providerConfig: new KubernetesApiAwsEksConfig { ClusterName = "prod", Region = region });

        await run.RunAsync(Render(Template.Context, Context(AccountType.AmazonWebServicesAccount, new AwsCredentials { AccessKey = accessKey, SecretKey = Secret }, endpoint), KubernetesApiHealthCheckStrategy.HealthCheckScript, plugin));

        if (native) run.Calls.ShouldNotContain(c => c.StartsWith("aws "), run.Diagnostics());

        return run;
    }

    // Each STS question asked, by the region it went to: "--region <r>" for the AWS CLI, "<query> --region=<r>" for squid-calamari.
    private static string[] StsCalls(KubectlContextScriptHarness run) => run.Calls.Where(c => c.StartsWith("aws sts get-caller-identity") || c.Contains("caller-arn")).Select(c => c.StartsWith("aws ") ? c.Split(' ').SkipWhile(a => a != "--region").Take(2).Aggregate((a, b) => $"{a} {b}") : $"{c.Split(' ')[2].Replace("--query=", "")} {c.Split(' ').Single(a => a.StartsWith("--region="))}").ToArray();

    private static void AssertNoSecretOrKeyId(KubectlContextScriptHarness run)
    {
        (run.Stdout + run.Stderr).ShouldNotContain(Secret);
        (run.Stdout + run.Stderr).ShouldNotContain(AccessKey);
    }

    private static string Verdict(KubectlContextScriptHarness run) => run.Stderr.Split('\n').SingleOrDefault(l => l.StartsWith("DIAGNOSIS: "));
}
