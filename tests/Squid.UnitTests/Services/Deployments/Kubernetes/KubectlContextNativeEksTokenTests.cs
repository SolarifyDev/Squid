using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Squid.Core.Services.DeploymentExecution.Kubernetes;
using Squid.Core.Services.DeploymentExecution.Transport;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Account;
using Squid.Message.Models.Deployments.Machine;
using static Squid.UnitTests.Services.Deployments.Kubernetes.KubectlContextScriptHarness;

namespace Squid.UnitTests.Services.Deployments.Kubernetes;

/// <summary>
/// The kubectl-context templates with squid-calamari as kubectl's EKS token plugin, end to end: the real templates under
/// bash, the real kubectl, and (where a token is needed) the real squid-calamari binary against a local API server that
/// verifies the token's AWS signature (<see cref="FakeEksApiServer"/>). And the other half of the contract: without a
/// shipped squid-calamari, or for a mode or partition it does not sign for, the kubeconfig is exactly the AWS CLI one.
/// </summary>
[Collection(Squid.UnitTests.Support.KubectlContextScriptCollection.Name)]
public class KubectlContextNativeEksTokenTests
{
    private const string AccessKey = "AKIANATIVEE2E";
    private const string SecretKey = "native-e2e-secret/+=value";

    private static readonly KubernetesApiAwsEksConfig Eks = new() { ClusterName = "prod", Region = "us-east-1" };

    private static string RealPlugin => Path.Combine(AppContext.BaseDirectory, "squid-calamari");

    private static ScriptContext StaticKeys(string clusterUrl, KubernetesApiAwsEksConfig eks = null) => Context(AccountType.AmazonWebServicesAccount, new AwsCredentials { AccessKey = AccessKey, SecretKey = SecretKey }, EksEndpoint(clusterUrl, eks ?? Eks));

    private static ScriptContext RoleAccount(string clusterUrl, KubernetesApiAwsEksConfig eks) => Context(AccountType.AmazonWebServicesRoleAccount, new AwsRoleCredentials { AccessKey = AccessKey, SecretKey = SecretKey, RoleArn = "arn:aws:iam::111122223333:role/deployer", SessionDuration = "1800", ExternalId = "ext-account-secret" }, EksEndpoint(clusterUrl, eks));

    // The local API server's certificate is self-signed.
    private static KubernetesApiEndpointDto EksEndpoint(string clusterUrl, KubernetesApiAwsEksConfig eks)
    {
        var endpoint = Endpoint(clusterUrl: clusterUrl, providerType: KubernetesApiEndpointProviderType.AwsEks, providerConfig: eks);
        endpoint.SkipTlsVerification = "True";

        return endpoint;
    }

    // === The real plugin: kubectl runs squid-calamari and the cluster accepts the token ===

    [Fact]
    public async Task RealPlugin_InsideTheScript_kubectlSendsATokenTheClusterAccepts_AndNoSecretLeaks()
    {
        if (OperatingSystem.IsWindows()) return;

        await using var server = await FakeEksApiServer.StartAsync("prod", "us-east-1", AccessKey, SecretKey);
        using var run = new KubectlContextScriptHarness();
        run.UseRealKubectl();
        run.HideTool("aws");

        await run.RunAsync(Render(Template.Context, StaticKeys(server.Url), """cp "$KUBECONFIG" "$PWD/kubeconfig.copy" && "$KUBECTL_EXE" get --raw /api""", RealPlugin));

        run.ExitCode.ShouldBe(0, $"{run.Diagnostics()}\n{server.Describe()}");
        server.AcceptedAny.ShouldBeTrue(server.Describe());
        run.Stdout.ShouldContain($"  EKS token:   signed by Squid ({RealPlugin} kube-credential)");

        var exec = KubeconfigExec(Path.Combine(run.WorkDirectory, "kubeconfig.copy"));
        exec.Command.ShouldBe(RealPlugin);
        exec.Args.ShouldBe(new[] { "kube-credential", "--provider=aws-eks", "--cluster-name=prod", "--region=us-east-1" });
        exec.Env["AWS_ACCESS_KEY_ID"].ShouldBe(AccessKey);
        exec.Env["AWS_SECRET_ACCESS_KEY"].ShouldBe(SecretKey);
        (run.Stdout + run.Stderr).ShouldNotContain(SecretKey);
    }

    [Fact]
    public async Task RealPlugin_SetupKubeconfig_AuthenticatesASeparateProcessThatHasNoAwsEnvironment()
    {
        if (OperatingSystem.IsWindows()) return;

        await using var server = await FakeEksApiServer.StartAsync("prod", "us-east-1", AccessKey, SecretKey);
        using var run = new KubectlContextScriptHarness();
        run.UseRealKubectl();

        await run.RunAsync(Render(Template.Setup, StaticKeys(server.Url), credentialPlugin: RealPlugin));

        run.ExitCode.ShouldBe(0, run.Diagnostics());
        var kubeconfig = run.Stdout.Split('\n').Single(l => l.StartsWith("SQUID_KUBECONFIG="))["SQUID_KUBECONFIG=".Length..].Trim();

        // Like a PowerShell / Python user script: a new process with only the kubeconfig, no AWS_* variables.
        var (exit, output) = await RunKubectlAsync(kubeconfig, "get", "--raw", "/api");

        exit.ShouldBe(0, $"{output}\n{server.Describe()}");
        server.AcceptedAny.ShouldBeTrue(server.Describe());
        output.ShouldNotContain(SecretKey);
    }

    [Fact]
    public async Task RealPlugin_RoleAccount_StsUnreachable_ReportsTheCause_NotAMissingTool()
    {
        if (OperatingSystem.IsWindows()) return;

        await using var server = await FakeEksApiServer.StartAsync("prod", "us-east-1", AccessKey, SecretKey);
        using var run = new KubectlContextScriptHarness();
        run.UseRealKubectl();
        run.HideTool("aws");

        // squid-calamari reaches STS through a proxy that refuses connections; the API server is local and bypasses it.
        run.SetEnv("HTTPS_PROXY", $"http://127.0.0.1:{ClosedPort()}");
        run.SetEnv("NO_PROXY", "127.0.0.1,localhost");

        await run.RunAsync(Render(Template.Context, RoleAccount(server.Url, Eks), """cp "$KUBECONFIG" "$PWD/kubeconfig.copy"; "$KUBECTL_EXE" get --raw /api""", RealPlugin));

        run.ExitCode.ShouldNotBe(0, run.Diagnostics());
        run.Stderr.ShouldContain("DIAGNOSIS: Squid's aws-eks credential plugin could not get a Kubernetes token: Squid could not reach AWS at https://sts.us-east-1.amazonaws.com/ while assuming role arn:aws:iam::111122223333:role/deployer:", Case.Sensitive, run.Diagnostics());
        KubernetesConnectionFailureClassifier.Classify((run.Stdout + "\n" + run.Stderr).Split('\n')).ShouldStartWith("Squid's aws-eks credential plugin could not get a Kubernetes token: Squid could not reach AWS");
        server.Verdicts.ShouldBeEmpty("no token, so kubectl never reached the cluster");

        var exec = KubeconfigExec(Path.Combine(run.WorkDirectory, "kubeconfig.copy"));
        exec.Args.ShouldNotContain(a => a.Contains("ext-account-secret") || a.Contains(SecretKey));
        (run.Stdout + run.Stderr).ShouldNotContain("ext-account-secret");
        (run.Stdout + run.Stderr).ShouldNotContain(SecretKey);
    }

    // === Script wiring: what the kubeconfig tells kubectl to run, per account mode ===

    [Theory]
    [InlineData(Template.Context)]
    [InlineData(Template.Setup)]
    public async Task Native_RoleAccountAndEndpointRole_ChainTravelsAsArguments_SecretsOnlyAsExecEnv_NoAwsCli(Template template)
    {
        if (OperatingSystem.IsWindows()) return;

        using var run = new KubectlContextScriptHarness();
        run.UseRealKubectlForConfig();
        var plugin = run.InstallStubCredentialPlugin();
        run.HideTool("aws");
        var eks = new KubernetesApiAwsEksConfig { ClusterName = "prod", Region = "eu-west-1", AssumeRoleArn = "arn:aws:iam::444455556666:role/eks-admin", AssumeRoleExternalId = "ext-endpoint-secret" };

        await run.RunAsync(Render(template, RoleAccount("https://k8s.example.com:6443", eks), """cp "$KUBECONFIG" "$PWD/kubeconfig.copy" """, plugin));

        run.ExitCode.ShouldBe(0, run.Diagnostics());
        run.Calls.ShouldNotContain(c => c.StartsWith("aws "));
        run.Stdout.ShouldContain("Assuming endpoint-level AWS role: arn:aws:iam::444455556666:role/eks-admin");

        var exec = KubeconfigExec(KubeconfigOf(run, template));
        exec.Command.ShouldBe(plugin);
        exec.Args.ShouldBe(new[] { "kube-credential", "--provider=aws-eks", "--cluster-name=prod", "--region=eu-west-1", "--assume-role-arn=arn:aws:iam::111122223333:role/deployer", "--assume-role-duration-seconds=1800", "--assume-role-external-id-env=SQUID_AWS_EXTERNAL_ID_1", "--assume-role-arn=arn:aws:iam::444455556666:role/eks-admin", "--assume-role-external-id-env=SQUID_AWS_EXTERNAL_ID_2" });
        exec.Env["AWS_ACCESS_KEY_ID"].ShouldBe(AccessKey);
        exec.Env["AWS_SECRET_ACCESS_KEY"].ShouldBe(SecretKey);
        exec.Env["SQUID_AWS_EXTERNAL_ID_1"].ShouldBe("ext-account-secret");
        exec.Env["SQUID_AWS_EXTERNAL_ID_2"].ShouldBe("ext-endpoint-secret");
        (run.Stdout + run.Stderr).ShouldNotContain("ext-account-secret");
    }

    [Fact]
    public async Task Native_Oidc_KubeconfigCarriesTheWebIdentity_WithoutTheCliOnlyRoleArnArgument()
    {
        if (OperatingSystem.IsWindows()) return;

        using var run = new KubectlContextScriptHarness();
        run.UseRealKubectlForConfig();
        var plugin = run.InstallStubCredentialPlugin();
        var context = Context(AccountType.AmazonWebServicesOidcAccount, new AwsOidcCredentials { RoleArn = "arn:aws:iam::1:role/oidc", WebIdentityToken = "jwt-token" }, Endpoint(providerType: KubernetesApiEndpointProviderType.AwsEks, providerConfig: Eks));

        await run.RunAsync(Render(Template.Setup, context, credentialPlugin: plugin));

        run.ExitCode.ShouldBe(0, run.Diagnostics());
        var exec = KubeconfigExec(KubeconfigOf(run, Template.Setup));
        exec.Args.ShouldBe(new[] { "kube-credential", "--provider=aws-eks", "--cluster-name=prod", "--region=us-east-1" });
        exec.Env["AWS_ROLE_ARN"].ShouldBe("arn:aws:iam::1:role/oidc");
        File.ReadAllText(exec.Env["AWS_WEB_IDENTITY_TOKEN_FILE"]).ShouldBe("jwt-token");
    }

    /// <summary>Every AWS mode gets a token command: squid-calamari where it signs natively, the AWS CLI everywhere else, unchanged.</summary>
    [Theory]
    [InlineData("static", true, "us-east-1", true)]
    [InlineData("role", true, "us-east-1", true)]
    [InlineData("oidc", true, "us-east-1", true)]
    [InlineData("static", true, "cn-north-1", true)]
    [InlineData("instance-role", true, "us-east-1", false)]
    [InlineData("static", true, "us-iso-east-1", false)]
    [InlineData("static", false, "us-east-1", false)]
    [InlineData("role", false, "us-east-1", false)]
    [InlineData("oidc", false, "us-east-1", false)]
    [InlineData("instance-role", false, "us-east-1", false)]
    public async Task EveryAwsMode_GetsATokenCommand_NativeOnlyWhereItSigns(string mode, bool pluginShipped, string region, bool expectNative)
    {
        if (OperatingSystem.IsWindows()) return;

        using var run = new KubectlContextScriptHarness();
        run.UseRealKubectlForConfig();
        var plugin = pluginShipped ? run.InstallStubCredentialPlugin() : null;

        await run.RunAsync(Render(Template.Setup, Mode(mode, region), credentialPlugin: plugin));

        run.ExitCode.ShouldBe(0, run.Diagnostics());
        var exec = KubeconfigExec(KubeconfigOf(run, Template.Setup));

        if (expectNative)
        {
            exec.Command.ShouldBe(plugin);
            exec.Args.Take(4).ShouldBe(new[] { "kube-credential", "--provider=aws-eks", "--cluster-name=prod", $"--region={region}" });
            run.Calls.ShouldNotContain(c => c.StartsWith("aws "));
            return;
        }

        // Exactly the kubeconfig the AWS CLI path has always written.
        exec.Command.ShouldBe("aws");
        exec.Args.ShouldBe(new[] { "eks", "get-token", "--cluster-name", "prod", "--region", region }.Concat(mode == "oidc" ? new[] { "--role-arn", "arn:aws:iam::1:role/oidc" } : Array.Empty<string>()));
        run.Stdout.ShouldNotContain("EKS token:");

        if (mode == "role") run.Calls.ShouldContain(c => c.StartsWith("aws sts assume-role --role-arn arn:aws:iam::111122223333:role/deployer --role-session-name squid-deploy --duration-seconds 1800 --external-id ext-account-secret"), run.Diagnostics());
    }

    private static ScriptContext Mode(string mode, string region)
    {
        var eks = new KubernetesApiAwsEksConfig { ClusterName = "prod", Region = region, UseInstanceRole = mode == "instance-role" };

        return mode switch
        {
            "static" => StaticKeys("https://k8s.example.com:6443", eks),
            "role" => RoleAccount("https://k8s.example.com:6443", eks),
            "oidc" => Context(AccountType.AmazonWebServicesOidcAccount, new AwsOidcCredentials { RoleArn = "arn:aws:iam::1:role/oidc", WebIdentityToken = "jwt" }, Endpoint(providerType: KubernetesApiEndpointProviderType.AwsEks, providerConfig: eks)),
            _ => Context(null, null, Endpoint(providerType: KubernetesApiEndpointProviderType.AwsEks, providerConfig: eks))
        };
    }

    private static string KubeconfigOf(KubectlContextScriptHarness run, Template template) => template == Template.Setup ? run.Stdout.Split('\n').Single(l => l.StartsWith("SQUID_KUBECONFIG="))["SQUID_KUBECONFIG=".Length..].Trim() : Path.Combine(run.WorkDirectory, "kubeconfig.copy");

    private sealed record ExecConfig(string Command, string[] Args, Dictionary<string, string> Env);

    /// <summary>The <c>exec</c> of the kubeconfig's user, read back by the real kubectl.</summary>
    private static ExecConfig KubeconfigExec(string kubeconfig)
    {
        var (exit, json) = RunKubectlAsync(kubeconfig, "config", "view", "--raw", "-o", "json").GetAwaiter().GetResult();

        exit.ShouldBe(0, json);

        var exec = JsonDocument.Parse(json).RootElement.GetProperty("users").EnumerateArray().Single(u => u.GetProperty("name").GetString() == "squid-user").GetProperty("user").GetProperty("exec");
        var args = exec.TryGetProperty("args", out var a) ? a.EnumerateArray().Select(x => x.GetString()).ToArray() : Array.Empty<string>();
        var env = exec.TryGetProperty("env", out var e) && e.ValueKind == JsonValueKind.Array ? e.EnumerateArray().ToDictionary(x => x.GetProperty("name").GetString(), x => x.GetProperty("value").GetString()) : new Dictionary<string, string>();

        return new ExecConfig(exec.GetProperty("command").GetString(), args, env);
    }

    private static async Task<(int ExitCode, string Output)> RunKubectlAsync(string kubeconfig, params string[] args)
    {
        var kubectl = (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(':').Select(d => Path.Combine(d, "kubectl")).FirstOrDefault(File.Exists) ?? throw new InvalidOperationException("these tests need a real kubectl on PATH");
        var startInfo = new ProcessStartInfo(kubectl) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };

        foreach (var arg in new[] { "--kubeconfig", kubeconfig }.Concat(args)) startInfo.ArgumentList.Add(arg);

        startInfo.Environment.Clear();
        startInfo.Environment["PATH"] = "/usr/bin:/bin";
        startInfo.Environment["HOME"] = Path.GetTempPath();

        // The test build of squid-calamari is framework-dependent (the shipped one is self-contained); let it find .NET.
        if (Environment.GetEnvironmentVariable("DOTNET_ROOT") is { Length: > 0 } dotnetRoot) startInfo.Environment["DOTNET_ROOT"] = dotnetRoot;

        using var process = System.Diagnostics.Process.Start(startInfo)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(60));

        return (process.ExitCode, await stdout + await stderr);
    }

    private static int ClosedPort()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();

        return port;
    }
}
