using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Squid.CloudAuth.Aws;
using Squid.Core.Services.DeploymentExecution.Kubernetes;
using Squid.Core.Services.DeploymentExecution.Transport;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Account;
using Squid.Message.Models.Deployments.Machine;
using static Squid.UnitTests.Services.Deployments.Kubernetes.KubectlContextScriptHarness;

namespace Squid.UnitTests.Services.Deployments.Kubernetes;

/// <summary>
/// E2E (high fidelity): the real kubectl-context templates under bash, the real kubectl and the real squid-calamari built
/// from this branch, against a local TLS API server that verifies the EKS token's SigV4 signature, expiry window,
/// <c>x-k8s-aws-id</c> and STS host (<see cref="FakeEksApiServer"/>), and a local STS / EKS (<see cref="FakeAwsServer"/>)
/// reached through the standard <c>AWS_ENDPOINT_URL_*</c> variables. Covers the success paths of every natively signed
/// account type, the failure paths with their exact messages, token refresh, parallel isolation, and that no secret
/// reaches an argv, a log, the kubeconfig or a leftover file.
/// </summary>
[Collection(Squid.UnitTests.Support.KubectlContextScriptCollection.Name)]
public class KubectlContextNativeEksTokenTests
{
    private const string Identity = "account 'ops' (id 5, AmazonWebServicesAccount)";

    // Unique per test run, so a leak scan cannot be confused by another run's files.
    private static readonly string Secret = $"secret-{Guid.NewGuid():N}/+=";
    private static readonly string AccessKey = "AKIANATIVE" + Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
    private static readonly string ExternalId = $"ext-{Guid.NewGuid():N}";

    private static readonly KubernetesApiAwsEksConfig Eks = new() { ClusterName = "prod", Region = "us-east-1" };

    private static string RealPlugin => Path.Combine(AppContext.BaseDirectory, "squid-calamari");

    private static Dictionary<string, string> Keys(params (string AccessKey, string Secret)[] keys) => keys.ToDictionary(k => k.AccessKey, k => k.Secret);

    // === Success: kubectl runs squid-calamari and the cluster accepts the token ===

    [Fact]
    public async Task StaticKey_InsideTheScript_ClusterAcceptsTheToken_NoSecretInArgvLogsKubeconfigOrLeftoverFiles()
    {
        if (OperatingSystem.IsWindows()) return;

        await using var cluster = await FakeEksApiServer.StartAsync("prod", "us-east-1", Keys((AccessKey, Secret)));
        using var run = NativeRun(out var plugin);

        await run.RunAsync(Render(Template.Context, StaticKeys(cluster.Url), CopyKubeconfigThen("\"$KUBECTL_EXE\" get --raw /api"), plugin));

        run.ExitCode.ShouldBe(0, $"{run.Diagnostics()}\n{cluster.Describe()}");
        cluster.AcceptedAny.ShouldBeTrue(cluster.Describe());
        run.Stdout.ShouldContain($"  EKS token:   signed by Squid ({plugin} kube-credential)");

        var exec = KubeconfigExec(CopiedKubeconfig(run), CopiedKubeconfigDirectory(run));
        exec.Command.ShouldBe(plugin);
        exec.Args.ShouldBe(new[] { "kube-credential", "--provider=aws-eks", "--cluster-name=prod", "--region=us-east-1" });
        exec.Env.Keys.ShouldBe(new[] { "SQUID_KUBE_CREDENTIAL_FILE" });
        File.Exists(exec.Env["SQUID_KUBE_CREDENTIAL_FILE"]).ShouldBeFalse("the script deletes the credential file when it ends");

        AssertNoSecretLeaked(run, Secret);
        PluginArgv(run).ShouldContain(a => a.StartsWith("kube-credential "), run.Diagnostics());
    }

    [Fact]
    public async Task StaticKey_SetupKubeconfig_AuthenticatesASeparateProcessWithNoAwsEnvironment()
    {
        if (OperatingSystem.IsWindows()) return;

        await using var cluster = await FakeEksApiServer.StartAsync("prod", "us-east-1", Keys((AccessKey, Secret)));
        using var run = NativeRun(out var plugin);

        await run.RunAsync(Render(Template.Setup, StaticKeys(cluster.Url), credentialPlugin: plugin));

        run.ExitCode.ShouldBe(0, run.Diagnostics());

        // Like a PowerShell / Python user script: a new process with only the kubeconfig, no AWS_* variables.
        var (exit, output) = await RunKubectlAsync(SetupKubeconfig(run), "get", "--raw", "/api");

        exit.ShouldBe(0, $"{output}\n{cluster.Describe()}");
        cluster.AcceptedAny.ShouldBeTrue(cluster.Describe());

        var credentialFile = KubeconfigExec(SetupKubeconfig(run)).Env["SQUID_KUBE_CREDENTIAL_FILE"];
        Path.GetFileName(Path.GetDirectoryName(credentialFile)).ShouldBe(Path.GetFileName(run.WorkDirectory.TrimEnd('/')), "the credential file lives in the step's work directory, deleted with it");
        File.GetUnixFileMode(credentialFile).ShouldBe(UnixFileMode.UserRead | UnixFileMode.UserWrite);
        ReadCredentialFile(credentialFile).ShouldBe(new Dictionary<string, string> { ["AWS_ACCESS_KEY_ID"] = AccessKey, ["AWS_SECRET_ACCESS_KEY"] = Secret });
        File.ReadAllText(SetupKubeconfig(run)).ShouldNotContain(Secret);
        (output + run.Stdout + run.Stderr + string.Join("\n", run.Calls)).ShouldNotContain(Secret);
    }

    [Fact]
    public async Task RoleAccountWithEndpointRole_AssumesBothInOrder_AndTheClusterAcceptsTheFinalRole()
    {
        if (OperatingSystem.IsWindows()) return;

        await using var aws = await FakeAwsServer.StartAsync();
        aws.AssumedRole("AssumeRole", "ASIAACCOUNTROLE", "account-role-secret", "account-role-session", "arn:aws:sts::111122223333:assumed-role/deployer/squid-deploy")
           .AssumedRole("AssumeRole", "ASIAENDPOINTROLE", "endpoint-role-secret", "endpoint-role-session", "arn:aws:sts::444455556666:assumed-role/eks-admin/squid-deploy");
        await using var cluster = await FakeEksApiServer.StartAsync("prod", "us-east-1", Keys(("ASIAENDPOINTROLE", "endpoint-role-secret")), aws.HostAndPort);
        using var run = NativeRun(out var plugin);
        run.SetEnv("AWS_ENDPOINT_URL_STS", aws.Url);

        var eks = new KubernetesApiAwsEksConfig { ClusterName = "prod", Region = "us-east-1", AssumeRoleArn = "arn:aws:iam::444455556666:role/eks-admin", AssumeRoleSessionDuration = "900" };
        await run.RunAsync(Render(Template.Context, RoleAccount(cluster.Url, eks), "\"$KUBECTL_EXE\" get --raw /api", plugin));

        run.ExitCode.ShouldBe(0, $"{run.Diagnostics()}\n{cluster.Describe()}");
        cluster.Verdicts.ShouldContain(v => v.Accepted && v.Detail.StartsWith("ASIAENDPOINTROLE "), cluster.Describe());

        var calls = aws.Requests.ToArray();
        calls.Select(c => c.Operation).ShouldBe(new[] { "AssumeRole", "AssumeRole" });
        calls[0].Body.ShouldBe($"Action=AssumeRole&RoleArn=arn%3Aaws%3Aiam%3A%3A111122223333%3Arole%2Fdeployer&RoleSessionName=squid-deploy&DurationSeconds=1800&ExternalId={ExternalId}&Version=2011-06-15");
        calls[0].Authorization.ShouldStartWith($"AWS4-HMAC-SHA256 Credential={AccessKey}/");
        calls[1].Body.ShouldBe("Action=AssumeRole&RoleArn=arn%3Aaws%3Aiam%3A%3A444455556666%3Arole%2Feks-admin&RoleSessionName=squid-deploy&DurationSeconds=900&Version=2011-06-15");
        calls[1].Authorization.ShouldStartWith("AWS4-HMAC-SHA256 Credential=ASIAACCOUNTROLE/");

        AssertNoSecretLeaked(run, Secret);
        AssertNoSecretLeaked(run, ExternalId);
    }

    [Fact]
    public async Task Oidc_ExchangesTheWebIdentityToken_AndTheClusterAcceptsTheRole()
    {
        if (OperatingSystem.IsWindows()) return;

        var jwt = $"eyJ.{Guid.NewGuid():N}";
        await using var aws = await FakeAwsServer.StartAsync();
        aws.AssumedRole("AssumeRoleWithWebIdentity", "ASIAWEBIDENTITY", "web-identity-secret", "web-session", "arn:aws:sts::1:assumed-role/oidc/squid-deploy");
        await using var cluster = await FakeEksApiServer.StartAsync("prod", "us-east-1", Keys(("ASIAWEBIDENTITY", "web-identity-secret")), aws.HostAndPort);
        using var run = NativeRun(out var plugin);
        run.SetEnv("AWS_ENDPOINT_URL_STS", aws.Url);

        await run.RunAsync(Render(Template.Context, Oidc(cluster.Url, jwt), "\"$KUBECTL_EXE\" get --raw /api", plugin));

        run.ExitCode.ShouldBe(0, $"{run.Diagnostics()}\n{cluster.Describe()}");
        cluster.AcceptedAny.ShouldBeTrue(cluster.Describe());
        aws.Requests.Single().Body.ShouldBe($"Action=AssumeRoleWithWebIdentity&RoleArn=arn%3Aaws%3Aiam%3A%3A1%3Arole%2Foidc&RoleSessionName=squid-deploy&WebIdentityToken={jwt}&Version=2011-06-15");
        aws.Requests.Single().Authorization.ShouldBeEmpty("AssumeRoleWithWebIdentity is not signed");
        AssertNoSecretLeaked(run, jwt);
    }

    [Fact]
    public async Task TokenRefresh_EachKubectlRunAsksThePluginAgain_AndGetsAFreshlySignedToken()
    {
        if (OperatingSystem.IsWindows()) return;

        await using var cluster = await FakeEksApiServer.StartAsync("prod", "us-east-1", Keys((AccessKey, Secret)));
        using var run = NativeRun(out var plugin);

        // kubectl keeps an exec credential only in memory until its expirationTimestamp; a later kubectl asks again.
        await run.RunAsync(Render(Template.Context, StaticKeys(cluster.Url), "\"$KUBECTL_EXE\" get --raw /api && sleep 1.2 && \"$KUBECTL_EXE\" get --raw /api", plugin));

        run.ExitCode.ShouldBe(0, $"{run.Diagnostics()}\n{cluster.Describe()}");
        PluginArgv(run).Count(a => a.StartsWith("kube-credential ")).ShouldBe(2, run.Diagnostics());
        cluster.Verdicts.Where(v => v.Accepted).Select(v => v.Detail).Distinct().Count().ShouldBe(2, cluster.Describe());
    }

    // === Failures: each names its real cause ===

    [Fact]
    public async Task WrongSecret_ClusterRejects_DiagnosisSaysTheSecretDoesNotBelongToTheKey()
    {
        if (OperatingSystem.IsWindows()) return;

        await using var aws = await FakeAwsServer.StartAsync();
        aws.StsError("GetCallerIdentity", 403, "SignatureDoesNotMatch", "The request signature we calculated does not match the signature you provided.");
        await using var cluster = await FakeEksApiServer.StartAsync("prod", "us-east-1", Keys((AccessKey, "the-real-secret")), aws.HostAndPort);
        using var run = NativeRun(out var plugin);
        run.SetEnv("AWS_ENDPOINT_URL_STS", aws.Url);

        await run.RunAsync(Render(Template.Context, StaticKeys(cluster.Url), KubernetesApiHealthCheckStrategy.HealthCheckScript, plugin));

        run.ExitCode.ShouldNotBe(0, run.Diagnostics());
        cluster.Verdicts.ShouldContain(v => v.Detail == "signature does not match (wrong secret, cluster name or region)", cluster.Describe());
        Verdict(run).ShouldBe($"DIAGNOSIS: AWS rejected the secret key of {Identity}: SignatureDoesNotMatch, so the Secret Access Key does not belong to its access key ID. Enter the secret key issued with that access key, or create a new key pair (access key ****{AccessKey[^4..]}, a long-term key (AKIA); region us-east-1; STS {aws.Url}/).", run.Diagnostics());
        Verdict(run).ShouldBe("DIAGNOSIS: " + AwsKeyVerdicts.SecretDoesNotMatch(new AwsKeyCheck(Identity, AccessKey, "us-east-1", new Uri(aws.Url + "/"))));
        Classify(run).ShouldBe(Verdict(run)["DIAGNOSIS: ".Length..]);
        AssertNoSecretLeaked(run, Secret);
        (run.Stdout + run.Stderr).ShouldNotContain(AccessKey);
    }

    // The production case: a valid key, and a cluster in an opt-in region (ap-east-1) the key's AWS account has not enabled.
    // That region's STS answers InvalidClientTokenId as if the key did not exist; the partition's default STS knows it.
    [Fact]
    public async Task OptInRegionNotEnabled_ClusterRejects_DiagnosisSaysEnableTheRegion_ForTheKeysAccount()
    {
        if (OperatingSystem.IsWindows()) return;

        await using var aws = await FakeAwsServer.StartAsync();
        aws.StsError("GetCallerIdentity", 403, "InvalidClientTokenId", "The security token included in the request is invalid.", region: "ap-east-1")
           .Respond("GetCallerIdentity", 200, """<GetCallerIdentityResponse xmlns="https://sts.amazonaws.com/doc/2011-06-15/"><GetCallerIdentityResult><Arn>arn:aws:iam::123456789012:user/hk-deployer</Arn></GetCallerIdentityResult></GetCallerIdentityResponse>""", region: "us-east-1");
        await using var cluster = await FakeEksApiServer.StartAsync("prod", "ap-east-1", Keys((AccessKey, "only-this-region-knows")), aws.HostAndPort);
        using var run = NativeRun(out var plugin);
        run.SetEnv("AWS_ENDPOINT_URL_STS", aws.Url);

        await run.RunAsync(Render(Template.Context, StaticKeys(cluster.Url, new KubernetesApiAwsEksConfig { ClusterName = "prod", Region = "ap-east-1" }), KubernetesApiHealthCheckStrategy.HealthCheckScript, plugin));

        run.ExitCode.ShouldNotBe(0, run.Diagnostics());
        Verdict(run).ShouldBe($"DIAGNOSIS: AWS STS in region ap-east-1 does not recognize the credentials of {Identity} (InvalidClientTokenId), but the aws partition's STS {aws.Url}/ accepts them as arn:aws:iam::123456789012:user/hk-deployer: the key is valid, and region ap-east-1 is not enabled for AWS account 123456789012. Enable the opt-in region ap-east-1 for that account (AWS console: Account, AWS Regions), or use a key of the AWS account that runs the cluster ({AwsKeyVerdicts.Facts(new AwsKeyCheck(Identity, AccessKey, "ap-east-1", new Uri(aws.Url + "/")))}).", run.Diagnostics());

        var identityCalls = aws.Requests.Where(r => r.Operation == "GetCallerIdentity").ToArray();
        identityCalls.Select(r => FakeAwsServer.SigningRegion(r.Authorization)).ShouldBe(new[] { "ap-east-1", "us-east-1" }, "first the cluster's region, then the partition's default STS");
        identityCalls.ShouldAllBe(r => r.Authorization.StartsWith($"AWS4-HMAC-SHA256 Credential={AccessKey}/"));
        Classify(run).ShouldBe(Verdict(run)["DIAGNOSIS: ".Length..]);
        AssertNoSecretLeaked(run, Secret);
        (run.Stdout + run.Stderr).ShouldNotContain(AccessKey);
    }

    [Fact]
    public async Task UnknownKey_ClusterRejects_DiagnosisSaysAwsDoesNotKnowTheKeyId_InThePartitionEither()
    {
        if (OperatingSystem.IsWindows()) return;

        await using var aws = await FakeAwsServer.StartAsync();
        aws.StsError("GetCallerIdentity", 403, "InvalidClientTokenId", "The security token included in the request is invalid.", region: "ap-east-1")
           .StsError("GetCallerIdentity", 403, "InvalidClientTokenId", "The security token included in the request is invalid.", region: "us-east-1");
        // The fake API server names an unknown key in its 401 (EKS does not), so it knows this one with another secret.
        await using var cluster = await FakeEksApiServer.StartAsync("prod", "ap-east-1", Keys((AccessKey, "not-what-sts-knows")), aws.HostAndPort);
        using var run = NativeRun(out var plugin);
        run.SetEnv("AWS_ENDPOINT_URL_STS", aws.Url);

        await run.RunAsync(Render(Template.Context, StaticKeys(cluster.Url, new KubernetesApiAwsEksConfig { ClusterName = "prod", Region = "ap-east-1" }), KubernetesApiHealthCheckStrategy.HealthCheckScript, plugin));

        Verdict(run).ShouldBe("DIAGNOSIS: " + AwsKeyVerdicts.UnknownAccessKey(new AwsKeyCheck(Identity, AccessKey, "ap-east-1", new Uri(aws.Url + "/")), "aws", new Uri(aws.Url + "/")), run.Diagnostics());
        aws.Requests.Where(r => r.Operation == "GetCallerIdentity").Select(r => FakeAwsServer.SigningRegion(r.Authorization)).ShouldBe(new[] { "ap-east-1", "us-east-1" });
        AssertNoSecretLeaked(run, Secret);
        (run.Stdout + run.Stderr).ShouldNotContain(AccessKey);
    }

    [Fact]
    public async Task WrongClusterName_ClusterRejects_DiagnosisSaysTheClusterIsNotInTheRegion()
    {
        if (OperatingSystem.IsWindows()) return;

        await using var aws = await FakeAwsServer.StartAsync();
        aws.Respond("GetCallerIdentity", 200, """<GetCallerIdentityResponse xmlns="https://sts.amazonaws.com/doc/2011-06-15/"><GetCallerIdentityResult><Arn>arn:aws:iam::111122223333:user/ci</Arn></GetCallerIdentityResult></GetCallerIdentityResponse>""")
           .Respond("DescribeCluster", 404, """{"message":"No cluster found for name: staging."}""", "ResourceNotFoundException:http://internal.amazon.com/coral/com.amazonaws.eks/");
        await using var cluster = await FakeEksApiServer.StartAsync("prod", "us-east-1", Keys((AccessKey, Secret)), aws.HostAndPort);
        using var run = NativeRun(out var plugin);
        run.SetEnv("AWS_ENDPOINT_URL_STS", aws.Url);
        run.SetEnv("AWS_ENDPOINT_URL_EKS", aws.Url);

        await run.RunAsync(Render(Template.Context, StaticKeys(cluster.Url, new KubernetesApiAwsEksConfig { ClusterName = "staging", Region = "us-east-1" }), KubernetesApiHealthCheckStrategy.HealthCheckScript, plugin));

        run.ExitCode.ShouldNotBe(0, run.Diagnostics());
        cluster.Verdicts.ShouldContain(v => v.Detail.StartsWith("signature does not match"), cluster.Describe());
        Verdict(run).ShouldBe("DIAGNOSIS: EKS cluster 'staging' was not found in region 'us-east-1' (checked as arn:aws:iam::111122223333:user/ci). The token is signed for that cluster name, so the cluster rejects it. Fix the EKS cluster name or region on the target.", run.Diagnostics());
        aws.Requests.Single(r => r.Operation == "DescribeCluster").Authorization.ShouldStartWith($"AWS4-HMAC-SHA256 Credential={AccessKey}/");
    }

    [Fact]
    public async Task ExpiredToken_ClusterClockAhead_IsRejected_AsUnauthorized()
    {
        if (OperatingSystem.IsWindows()) return;

        await using var aws = await FakeAwsServer.StartAsync();
        aws.Respond("GetCallerIdentity", 200, """<GetCallerIdentityResponse xmlns="https://sts.amazonaws.com/doc/2011-06-15/"><GetCallerIdentityResult><Arn>arn:aws:iam::111122223333:user/ci</Arn></GetCallerIdentityResult></GetCallerIdentityResponse>""")
           .Respond("DescribeCluster", 200, "{\"cluster\":{\"endpoint\":\"PLACEHOLDER\"}}");
        await using var cluster = await FakeEksApiServer.StartAsync("prod", "us-east-1", Keys((AccessKey, Secret)), aws.HostAndPort, clockSkew: TimeSpan.FromMinutes(20));
        using var run = NativeRun(out var plugin);
        run.SetEnv("AWS_ENDPOINT_URL_STS", aws.Url);
        run.SetEnv("AWS_ENDPOINT_URL_EKS", aws.Url);

        await run.RunAsync(Render(Template.Context, StaticKeys(cluster.Url), "\"$KUBECTL_EXE\" get --raw /api", plugin));

        run.ExitCode.ShouldNotBe(0, run.Diagnostics());
        cluster.Verdicts.ShouldAllBe(v => !v.Accepted && v.Detail.StartsWith("token expired:"), cluster.Describe());
        run.Stderr.ShouldContain("You must be logged in to the server", Case.Sensitive, run.Diagnostics());
    }

    [Fact]
    public async Task AssumeRoleAccessDenied_PluginFails_WithTheExactCause()
    {
        if (OperatingSystem.IsWindows()) return;

        await using var aws = await FakeAwsServer.StartAsync();
        aws.StsError("AssumeRole", 403, "AccessDenied", "User: arn:aws:iam::111122223333:user/ci is not authorized to perform: sts:AssumeRole");
        await using var cluster = await FakeEksApiServer.StartAsync("prod", "us-east-1", Keys((AccessKey, Secret)), aws.HostAndPort);
        using var run = NativeRun(out var plugin);
        run.SetEnv("AWS_ENDPOINT_URL_STS", aws.Url);

        await run.RunAsync(Render(Template.Context, RoleAccount(cluster.Url, Eks), "\"$KUBECTL_EXE\" get --raw /api", plugin));

        run.ExitCode.ShouldNotBe(0, run.Diagnostics());
        var expected = $"Squid's aws-eks credential plugin could not get a Kubernetes token: AWS refused to let these credentials assume the role: AccessDenied — check the role ARN, its trust policy and the external id. (while assuming role arn:aws:iam::111122223333:role/deployer; An error occurred (AccessDenied) when calling the AssumeRole operation: User: arn:aws:iam::111122223333:user/ci is not authorized to perform: sts:AssumeRole)";
        Verdict(run).ShouldBe("DIAGNOSIS: " + expected, run.Diagnostics());
        Classify(run).ShouldBe(expected);
        cluster.Verdicts.ShouldBeEmpty("without a token kubectl never reaches the cluster");
        AssertNoSecretLeaked(run, ExternalId);
    }

    [Fact]
    public async Task WebIdentityTokenExpired_PluginFails_WithTheExactCause()
    {
        if (OperatingSystem.IsWindows()) return;

        await using var aws = await FakeAwsServer.StartAsync();
        aws.StsError("AssumeRoleWithWebIdentity", 400, "ExpiredTokenException", "Token expired: current date/time 1764400000 must be before the expiration date/time 1764300000");
        await using var cluster = await FakeEksApiServer.StartAsync("prod", "us-east-1", Keys((AccessKey, Secret)), aws.HostAndPort);
        using var run = NativeRun(out var plugin);
        run.SetEnv("AWS_ENDPOINT_URL_STS", aws.Url);

        await run.RunAsync(Render(Template.Context, Oidc(cluster.Url, "eyJ.expired"), "\"$KUBECTL_EXE\" get --raw /api", plugin));

        run.ExitCode.ShouldNotBe(0, run.Diagnostics());
        Classify(run).ShouldBe("Squid's aws-eks credential plugin could not get a Kubernetes token: AWS rejected the web identity token: ExpiredTokenException — it has expired or the role does not trust its issuer. (while exchanging the web identity token for role arn:aws:iam::1:role/oidc; An error occurred (ExpiredTokenException) when calling the AssumeRoleWithWebIdentity operation: Token expired: current date/time 1764400000 must be before the expiration date/time 1764300000)");
    }

    [Fact]
    public async Task StsUnreachable_PluginFails_SayingCheckTheNetwork_NotAMissingTool()
    {
        if (OperatingSystem.IsWindows()) return;

        await using var cluster = await FakeEksApiServer.StartAsync("prod", "us-east-1", Keys((AccessKey, Secret)));
        using var run = NativeRun(out var plugin);

        // squid-calamari reaches STS through a proxy that refuses connections; the API server is local and bypasses it.
        run.SetEnv("HTTPS_PROXY", $"http://127.0.0.1:{FakeEksApiServer.FreePort()}");
        run.SetEnv("NO_PROXY", "127.0.0.1,localhost");

        await run.RunAsync(Render(Template.Context, RoleAccount(cluster.Url, Eks), "\"$KUBECTL_EXE\" get --raw /api", plugin));

        run.ExitCode.ShouldNotBe(0, run.Diagnostics());
        Classify(run).ShouldStartWith("Squid's aws-eks credential plugin could not get a Kubernetes token: Squid could not reach AWS at https://sts.us-east-1.amazonaws.com/ while assuming role arn:aws:iam::111122223333:role/deployer:");
        Classify(run).ShouldEndWith("Check that the Squid server can reach AWS (proxy, firewall, DNS).");
        cluster.Verdicts.ShouldBeEmpty();
    }

    [Fact]
    public async Task StsHangs_PluginGivesUpWithinItsTimeout_AndSaysSo()
    {
        if (OperatingSystem.IsWindows()) return;

        await using var aws = await FakeAwsServer.StartAsync();
        aws.Delay = TimeSpan.FromMinutes(5);

        var watch = Stopwatch.StartNew();
        var (exit, stdout, stderr) = await RunPluginAsync(new[] { "kube-credential", "--provider=aws-eks", "--cluster-name=prod", "--region=us-east-1", "--assume-role-arn=arn:aws:iam::1:role/r" }, new() { ["AWS_ACCESS_KEY_ID"] = AccessKey, ["AWS_SECRET_ACCESS_KEY"] = Secret, ["AWS_ENDPOINT_URL_STS"] = aws.Url }, TimeSpan.FromSeconds(90));

        exit.ShouldBe(1, stderr);
        watch.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(60), "every AWS call is bounded by the plugin's 30 second HTTP timeout");
        stdout.ShouldBeEmpty();
        stderr.Trim().ShouldStartWith($"DIAGNOSIS: Squid's aws-eks credential plugin could not get a Kubernetes token: Squid could not reach AWS at {aws.Url}/ while assuming role arn:aws:iam::1:role/r: The request was canceled due to the configured HttpClient.Timeout of 30 seconds elapsing.");
    }

    [Theory]
    [InlineData(new[] { "kube-credential", "--provider=aws-eks", "--region=us-east-1" }, "DIAGNOSIS: Squid's aws-eks credential plugin could not get a Kubernetes token: --cluster-name is required.")]
    [InlineData(new[] { "kube-credential", "--provider=aws-eks", "--cluster-name=prod", "--region=us-east-1", "--assume-role-duration-seconds=900" }, "DIAGNOSIS: Squid's aws-eks credential plugin could not get a Kubernetes token: --assume-role-duration-seconds must follow the --assume-role-arn it applies to.")]
    [InlineData(new[] { "kube-credential", "--provider=oci-oke", "--cluster-name=prod" }, "DIAGNOSIS: Squid's oci-oke credential plugin could not get a Kubernetes token: Unknown credential provider 'oci-oke'. Known providers: aws-eks, azure-aks, gcp-gke.")]
    public async Task MalformedArguments_RealBinary_ExitsNonZeroWithOneDiagnosisLine(string[] args, string expected)
    {
        if (OperatingSystem.IsWindows()) return;

        var (exit, stdout, stderr) = await RunPluginAsync(args, new() { ["AWS_ACCESS_KEY_ID"] = AccessKey, ["AWS_SECRET_ACCESS_KEY"] = Secret }, TimeSpan.FromSeconds(60));

        exit.ShouldBe(1);
        stdout.ShouldBeEmpty();
        stderr.Trim().ShouldBe(expected);
    }

    // === Stability: parallel tokens never cross-contaminate ===

    [Fact]
    public async Task ParallelTokens_ForDifferentTargetsAndKeys_EachCarriesItsOwnIdentityAndCluster()
    {
        if (OperatingSystem.IsWindows()) return;

        var targets = Enumerable.Range(1, 8).Select(i => (Key: $"AKIAPARALLEL{i:D4}", Secret: $"parallel-secret-{i}-{Guid.NewGuid():N}", Cluster: $"cluster-{i}", Region: i % 2 == 0 ? "eu-west-1" : "us-east-1")).ToList();

        var runs = await Task.WhenAll(targets.Select(t => RunPluginAsync(new[] { "kube-credential", "--provider=aws-eks", $"--cluster-name={t.Cluster}", $"--region={t.Region}" }, new() { ["AWS_ACCESS_KEY_ID"] = t.Key, ["AWS_SECRET_ACCESS_KEY"] = t.Secret }, TimeSpan.FromSeconds(120))));

        for (var i = 0; i < targets.Count; i++)
        {
            runs[i].ExitCode.ShouldBe(0, runs[i].Stderr);

            var token = JsonDocument.Parse(runs[i].Stdout).RootElement.GetProperty("status").GetProperty("token").GetString();

            await using var cluster = await FakeEksApiServer.StartAsync(targets[i].Cluster, targets[i].Region, Keys((targets[i].Key, targets[i].Secret)));
            using var http = new System.Net.Http.HttpClient(new System.Net.Http.HttpClientHandler { ServerCertificateCustomValidationCallback = (_, _, _, _) => true });
            using var request = new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Get, cluster.Url + "/api");
            request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + token);

            (await http.SendAsync(request).WaitAsync(TimeSpan.FromSeconds(30))).StatusCode.ShouldBe(HttpStatusCode.OK, $"target {i}: {cluster.Describe()}");
        }
    }

    [Fact]
    public async Task ConsecutiveRuns_EachGetsItsOwnCredentialFile_AndNoneIsLeftBehind()
    {
        if (OperatingSystem.IsWindows()) return;

        await using var cluster = await FakeEksApiServer.StartAsync("prod", "us-east-1", Keys((AccessKey, Secret)));
        var credentialFiles = new List<string>();

        for (var i = 0; i < 2; i++)
        {
            using var run = NativeRun(out var plugin);

            await run.RunAsync(Render(Template.Context, StaticKeys(cluster.Url), "echo \"CREDENTIAL-FILE=$KUBE_CREDENTIAL_FILE\" && \"$KUBECTL_EXE\" get --raw /api", plugin));

            run.ExitCode.ShouldBe(0, run.Diagnostics());
            credentialFiles.Add(run.Stdout.Split('\n').Single(l => l.StartsWith("CREDENTIAL-FILE="))["CREDENTIAL-FILE=".Length..]);
        }

        credentialFiles.Distinct().Count().ShouldBe(2);
        credentialFiles.ShouldAllBe(f => !File.Exists(f));
        LeakedFiles(Secret).ShouldBeEmpty();
    }

    // === Script wiring per account type, without a cluster (stub plugin, real `kubectl config`) ===

    [Theory]
    [InlineData(Template.Context)]
    [InlineData(Template.Setup)]
    public async Task RoleAccountAndEndpointRole_ChainTravelsAsArguments_SecretsOnlyInTheCredentialFile_NoAwsCli(Template template)
    {
        if (OperatingSystem.IsWindows()) return;

        using var run = new KubectlContextScriptHarness();
        run.UseRealKubectlForConfig();
        var plugin = run.InstallStubCredentialPlugin();
        run.HideTool("aws");
        var eks = new KubernetesApiAwsEksConfig { ClusterName = "prod", Region = "eu-west-1", AssumeRoleArn = "arn:aws:iam::444455556666:role/eks-admin", AssumeRoleExternalId = "ext-endpoint-secret" };

        await run.RunAsync(Render(template, RoleAccount("https://k8s.example.com:6443", eks), CopyKubeconfigThen("true"), plugin));

        run.ExitCode.ShouldBe(0, run.Diagnostics());
        run.Calls.ShouldNotContain(c => c.StartsWith("aws "));
        run.Stdout.ShouldContain("Assuming endpoint-level AWS role: arn:aws:iam::444455556666:role/eks-admin");

        var kubeconfig = template == Template.Setup ? SetupKubeconfig(run) : CopiedKubeconfig(run);
        var exec = KubeconfigExec(kubeconfig, template == Template.Setup ? null : CopiedKubeconfigDirectory(run));
        exec.Command.ShouldBe(plugin);
        exec.Args.ShouldBe(new[] { "kube-credential", "--provider=aws-eks", "--cluster-name=prod", "--region=eu-west-1", "--assume-role-arn=arn:aws:iam::111122223333:role/deployer", "--assume-role-duration-seconds=1800", "--assume-role-external-id-env=SQUID_AWS_EXTERNAL_ID_1", "--assume-role-arn=arn:aws:iam::444455556666:role/eks-admin", "--assume-role-external-id-env=SQUID_AWS_EXTERNAL_ID_2" });
        exec.Env.Keys.ShouldBe(new[] { "SQUID_KUBE_CREDENTIAL_FILE" });

        var credentialFile = template == Template.Setup ? exec.Env["SQUID_KUBE_CREDENTIAL_FILE"] : Path.Combine(run.WorkDirectory, "credential.copy");
        ReadCredentialFile(credentialFile).ShouldBe(new Dictionary<string, string> { ["AWS_ACCESS_KEY_ID"] = AccessKey, ["AWS_SECRET_ACCESS_KEY"] = Secret, ["SQUID_AWS_EXTERNAL_ID_1"] = ExternalId, ["SQUID_AWS_EXTERNAL_ID_2"] = "ext-endpoint-secret" });
        File.ReadAllText(kubeconfig).ShouldNotContain(Secret);
        File.ReadAllText(kubeconfig).ShouldNotContain(ExternalId);
        (run.Stdout + run.Stderr + string.Join("\n", run.Calls)).ShouldNotContain(ExternalId);
    }

    /// <summary>
    /// Every AWS mode, with and without an endpoint role, across partitions, gets a token command: squid-calamari where it
    /// signs natively, the AWS CLI (exactly as before) everywhere else.
    /// </summary>
    [Theory]
    [InlineData("static", false, true, "us-east-1", true)]
    [InlineData("static", true, true, "us-east-1", true)]
    [InlineData("role", false, true, "us-east-1", true)]
    [InlineData("role-bare", false, true, "us-east-1", true)]
    [InlineData("role", true, true, "us-east-1", true)]
    [InlineData("oidc", false, true, "us-east-1", true)]
    [InlineData("oidc", true, true, "us-east-1", true)]
    [InlineData("static", false, true, "cn-north-1", true)]
    [InlineData("role", true, true, "cn-northwest-1", true)]
    [InlineData("static", false, true, "us-gov-west-1", true)]
    [InlineData("oidc", false, true, "us-gov-east-1", true)]
    [InlineData("instance-role", false, true, "us-east-1", false)]
    [InlineData("instance-role", true, true, "us-east-1", false)]
    [InlineData("static", false, true, "us-iso-east-1", false)]
    [InlineData("role", true, true, "us-isob-east-1", false)]
    [InlineData("static", false, false, "us-east-1", false)]
    [InlineData("static", true, false, "us-east-1", false)]
    [InlineData("role", false, false, "us-east-1", false)]
    [InlineData("role", true, false, "us-east-1", false)]
    [InlineData("oidc", false, false, "us-east-1", false)]
    [InlineData("oidc", true, false, "us-east-1", false)]
    [InlineData("instance-role", false, false, "us-east-1", false)]
    public async Task EveryAwsMode_GetsATokenCommand_NativeOnlyWhereItSigns(string mode, bool endpointRole, bool pluginShipped, string region, bool expectNative)
    {
        if (OperatingSystem.IsWindows()) return;

        using var run = new KubectlContextScriptHarness();
        run.UseRealKubectlForConfig();
        var plugin = pluginShipped ? run.InstallStubCredentialPlugin() : null;
        if (expectNative) run.HideTool("aws");

        await run.RunAsync(Render(Template.Setup, Mode(mode, region, endpointRole), credentialPlugin: plugin));

        run.ExitCode.ShouldBe(0, run.Diagnostics());
        var exec = KubeconfigExec(SetupKubeconfig(run));

        if (expectNative)
        {
            exec.Command.ShouldBe(plugin);
            exec.Args.ShouldBe(ExpectedPluginArgs(mode, region, endpointRole));
            exec.Env.Keys.ShouldBe(new[] { "SQUID_KUBE_CREDENTIAL_FILE" });
            ReadCredentialFile(exec.Env["SQUID_KUBE_CREDENTIAL_FILE"]).Keys.ShouldBe(ExpectedCredentialNames(mode, endpointRole), ignoreOrder: true);
            run.Calls.ShouldNotContain(c => c.StartsWith("aws "));
            return;
        }

        // Exactly the kubeconfig the AWS CLI path has always written.
        exec.Command.ShouldBe("aws");
        exec.Args.ShouldBe(new[] { "eks", "get-token", "--cluster-name", "prod", "--region", region }.Concat(mode == "oidc" ? new[] { "--role-arn", "arn:aws:iam::1:role/oidc" } : Array.Empty<string>()));
        exec.Env.Keys.ShouldNotContain("SQUID_KUBE_CREDENTIAL_FILE");
        run.Stdout.ShouldNotContain("EKS token:");
        run.WorkDirectory.ShouldSatisfyAllConditions(d => Directory.GetFiles(d, "kube-cred-*").ShouldBeEmpty());

        if (mode == "role") run.Calls.ShouldContain(c => c.StartsWith("aws sts assume-role --role-arn arn:aws:iam::111122223333:role/deployer --role-session-name squid-deploy --duration-seconds 1800 --cli-input-json file://"), run.Diagnostics());
        if (mode == "role") run.Calls.ShouldContain($"aws-input {{\"ExternalId\": \"{ExternalId}\"}}", run.Diagnostics());
        if (endpointRole) run.Calls.ShouldContain(c => c.StartsWith("aws sts assume-role --role-arn arn:aws:iam::444455556666:role/eks-admin --role-session-name squid-deploy"), run.Diagnostics());
    }

    private static string[] ExpectedPluginArgs(string mode, string region, bool endpointRole)
    {
        var args = new List<string> { "kube-credential", "--provider=aws-eks", "--cluster-name=prod", $"--region={region}" };

        if (mode == "role") args.AddRange(new[] { "--assume-role-arn=arn:aws:iam::111122223333:role/deployer", "--assume-role-duration-seconds=1800", "--assume-role-external-id-env=SQUID_AWS_EXTERNAL_ID_1" });
        if (mode == "role-bare") args.Add("--assume-role-arn=arn:aws:iam::111122223333:role/deployer");
        if (endpointRole) args.AddRange(new[] { "--assume-role-arn=arn:aws:iam::444455556666:role/eks-admin", "--assume-role-duration-seconds=900", $"--assume-role-external-id-env=SQUID_AWS_EXTERNAL_ID_{(mode == "role" ? 2 : 1)}" });

        return args.ToArray();
    }

    private static string[] ExpectedCredentialNames(string mode, bool endpointRole)
    {
        var names = mode == "oidc" ? new List<string> { "AWS_WEB_IDENTITY_TOKEN_FILE", "AWS_ROLE_ARN" } : new List<string> { "AWS_ACCESS_KEY_ID", "AWS_SECRET_ACCESS_KEY" };

        if (mode == "role") names.Add("SQUID_AWS_EXTERNAL_ID_1");
        if (endpointRole) names.Add($"SQUID_AWS_EXTERNAL_ID_{(mode == "role" ? 2 : 1)}");

        return names.ToArray();
    }

    // === Contexts ===

    private static ScriptContext StaticKeys(string clusterUrl, KubernetesApiAwsEksConfig eks = null) => Context(AccountType.AmazonWebServicesAccount, new AwsCredentials { AccessKey = AccessKey, SecretKey = Secret }, EksEndpoint(clusterUrl, eks ?? Eks));

    private static ScriptContext RoleAccount(string clusterUrl, KubernetesApiAwsEksConfig eks, bool bare = false) => Context(AccountType.AmazonWebServicesRoleAccount, new AwsRoleCredentials { AccessKey = AccessKey, SecretKey = Secret, RoleArn = "arn:aws:iam::111122223333:role/deployer", SessionDuration = bare ? null : "1800", ExternalId = bare ? null : ExternalId }, EksEndpoint(clusterUrl, eks));

    private static ScriptContext Oidc(string clusterUrl, string jwt, KubernetesApiAwsEksConfig eks = null) => Context(AccountType.AmazonWebServicesOidcAccount, new AwsOidcCredentials { RoleArn = "arn:aws:iam::1:role/oidc", WebIdentityToken = jwt }, EksEndpoint(clusterUrl, eks ?? Eks));

    private static ScriptContext Mode(string mode, string region, bool endpointRole)
    {
        var eks = new KubernetesApiAwsEksConfig { ClusterName = "prod", Region = region, UseInstanceRole = mode == "instance-role" };

        if (endpointRole) (eks.AssumeRoleArn, eks.AssumeRoleSessionDuration, eks.AssumeRoleExternalId) = ("arn:aws:iam::444455556666:role/eks-admin", "900", "ext-endpoint-secret");

        const string url = "https://k8s.example.com:6443";

        return mode switch
        {
            "static" => StaticKeys(url, eks),
            "role" => RoleAccount(url, eks),
            "role-bare" => RoleAccount(url, eks, bare: true),
            "oidc" => Oidc(url, "jwt", eks),
            _ => Context(null, null, EksEndpoint(url, eks))
        };
    }

    // The local API server's certificate is self-signed.
    private static KubernetesApiEndpointDto EksEndpoint(string clusterUrl, KubernetesApiAwsEksConfig eks)
    {
        var endpoint = Endpoint(clusterUrl: clusterUrl, providerType: KubernetesApiEndpointProviderType.AwsEks, providerConfig: eks);
        endpoint.SkipTlsVerification = "True";

        return endpoint;
    }

    // === Helpers ===

    /// <summary>Real kubectl, no AWS CLI, and the real squid-calamari behind a wrapper that records each argv it is run with.</summary>
    private static KubectlContextScriptHarness NativeRun(out string plugin)
    {
        var run = new KubectlContextScriptHarness();
        run.UseRealKubectl();
        run.HideTool("aws");

        plugin = Path.Combine(run.PluginDirectory, "squid-calamari-argv");
        File.WriteAllText(plugin, $"#!/bin/bash\nprintf 'plugin-argv %s\\n' \"$*\" >> \"$STUB_LOG\"\nexec '{RealPlugin}' \"$@\"\n");
        File.SetUnixFileMode(plugin, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        if (Environment.GetEnvironmentVariable("DOTNET_ROOT") is { Length: > 0 } dotnetRoot) run.SetEnv("DOTNET_ROOT", dotnetRoot);

        return run;
    }

    private static string CopyKubeconfigThen(string command) => $"cp \"$KUBECONFIG\" \"$PWD/kubeconfig.copy\"; printf %s \"${{KUBECONFIG%/*}}\" > \"$PWD/kubeconfig.dir\"; if [ -n \"${{KUBE_CREDENTIAL_FILE:-}}\" ]; then cp \"$KUBE_CREDENTIAL_FILE\" \"$PWD/credential.copy\"; fi; {command}";

    private static IEnumerable<string> PluginArgv(KubectlContextScriptHarness run) => run.Calls.Where(c => c.StartsWith("plugin-argv ")).Select(c => c["plugin-argv ".Length..]);

    private static string SetupKubeconfig(KubectlContextScriptHarness run) => run.Stdout.Split('\n').Single(l => l.StartsWith("SQUID_KUBECONFIG="))["SQUID_KUBECONFIG=".Length..].Trim();

    private static string Verdict(KubectlContextScriptHarness run) => run.Stderr.Split('\n').FirstOrDefault(l => l.StartsWith("DIAGNOSIS: "));

    private static string Classify(KubectlContextScriptHarness run) => KubernetesConnectionFailureClassifier.Classify((run.Stdout + "\n" + run.Stderr).Split('\n'));

    private static Dictionary<string, string> ReadCredentialFile(string path) => File.ReadAllLines(path).Where(l => l.Contains('=')).ToDictionary(l => l[..l.IndexOf('=')], l => Encoding.UTF8.GetString(Convert.FromBase64String(l[(l.IndexOf('=') + 1)..])));

    /// <summary>The secret appears in no argv the plugin ran with, no output or log, and no file left in the work or temp directory.</summary>
    private static void AssertNoSecretLeaked(KubectlContextScriptHarness run, string secret)
    {
        PluginArgv(run).ShouldNotContain(a => a.Contains(secret));
        run.Calls.ShouldNotContain(c => c.Contains(secret), "no kubectl / aws / plugin argv carries the secret");
        (run.Stdout + run.Stderr).ShouldNotContain(secret);
        LeakedFiles(secret, run.WorkDirectory).ShouldBeEmpty();
    }

    private static List<string> LeakedFiles(string secret, string workDirectory = null)
    {
        var temp = new[] { "/tmp", Path.GetTempPath() }.Distinct().SelectMany(d => Directory.GetFiles(d).Where(f => Path.GetFileName(f).StartsWith("kube-cred-") || Path.GetFileName(f).StartsWith("kubectl-config-") || Path.GetFileName(f).StartsWith("cred-") || Path.GetFileName(f).StartsWith("aws-token-")));
        var work = workDirectory == null ? Enumerable.Empty<string>() : Directory.GetFiles(workDirectory, "*", SearchOption.AllDirectories).Where(f => !Path.GetFileName(f).StartsWith("script-") && Path.GetFileName(f) != "calls.log");

        return temp.Concat(work).Where(f => SafeRead(f).Contains(secret)).ToList();
    }

    private static string SafeRead(string path)
    {
        try { return File.ReadAllText(path); } catch { return string.Empty; }
    }

    private sealed record ExecConfig(string Command, string[] Args, Dictionary<string, string> Env);

    /// <summary>The <c>exec</c> of the kubeconfig's user, read back by the real kubectl.</summary>
    private static ExecConfig KubeconfigExec(string kubeconfig, string writtenIn = null)
    {
        var (exit, json) = RunKubectlAsync(kubeconfig, "config", "view", "--raw", "-o", "json").GetAwaiter().GetResult();

        exit.ShouldBe(0, json);

        var exec = JsonDocument.Parse(json).RootElement.GetProperty("users").EnumerateArray().Single(u => u.GetProperty("name").GetString() == "squid-user").GetProperty("user").GetProperty("exec");
        var args = exec.TryGetProperty("args", out var a) && a.ValueKind == JsonValueKind.Array ? a.EnumerateArray().Select(x => x.GetString()).ToArray() : Array.Empty<string>();
        var env = exec.TryGetProperty("env", out var e) && e.ValueKind == JsonValueKind.Array ? e.EnumerateArray().ToDictionary(x => x.GetProperty("name").GetString(), x => x.GetProperty("value").GetString()) : new Dictionary<string, string>();

        return new ExecConfig(ResolveExecCommand(writtenIn ?? Path.GetDirectoryName(Path.GetFullPath(kubeconfig))!, exec.GetProperty("command").GetString()), args, env);
    }

    /// <summary>
    /// The executable kubectl runs: recent kubectl stores a command under the kubeconfig's directory relative to it, and
    /// resolves a command containing a '/' against that directory again (a bare name is looked up on PATH).
    /// </summary>
    private static string ResolveExecCommand(string kubeconfigDirectory, string command) => command.Contains('/') && !Path.IsPathRooted(command) ? Path.GetFullPath(Path.Combine(kubeconfigDirectory, command)) : command;

    // A copy of the script's kubeconfig: kubectl resolves its relative paths against the directory the original was written in.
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

        // The test build of squid-calamari is framework-dependent (the shipped one is self-contained); let it find .NET.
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
