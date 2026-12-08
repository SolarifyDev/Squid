using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Squid.Core.Services.DeploymentExecution.Kubernetes;
using Squid.Core.Services.DeploymentExecution.Transport;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Account;
using Squid.Message.Models.Deployments.Machine;
using static Squid.UnitTests.Services.Deployments.Kubernetes.KubectlContextScriptHarness;

namespace Squid.UnitTests.Services.Deployments.Kubernetes;

/// <summary>
/// Non-breaking proof for servers without squid-calamari: every AWS mode (with and without an endpoint role), in both bash
/// templates, runs exactly as it did before native EKS tokens — the same kubectl / aws calls with the same arguments,
/// the same output and the same 401 diagnostics. AwsCliPath.golden.txt was captured by running the templates of the
/// commit before native tokens (f8bb1282) through this harness with these inputs; it must only change when the AWS CLI
/// path is changed on purpose.
/// </summary>
[Collection(Squid.UnitTests.Support.KubectlContextScriptCollection.Name)]
public class KubectlContextAwsCliPathGoldenTests
{
    public static IEnumerable<object[]> Cases() => new[] { "static", "static+ep", "role", "role+ep", "oidc", "oidc+ep", "instance", "instance+ep" }.SelectMany(m => new[] { new object[] { m, Template.Context }, new object[] { m, Template.Setup } });

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task WithoutSquidCalamari_EveryAwsMode_RunsExactlyAsBefore(string mode, Template template)
    {
        if (OperatingSystem.IsWindows()) return;

        using var run = new KubectlContextScriptHarness();
        run.SetEnv("STUB_API_ERROR", "error: You must be logged in to the server (Unauthorized)");

        await run.RunAsync(Render(template, Context(mode), "kubectl get --raw /api", credentialPlugin: null));

        Normalize(run).TrimEnd('\n').ShouldBe(Golden(mode, template));
    }

    private static string Normalize(KubectlContextScriptHarness run)
    {
        var text = $"exit={run.ExitCode}\n" + string.Join("\n", run.Calls) + "\n--stdout--\n" + run.Stdout + "--stderr--\n" + run.Stderr;

        return Regex.Replace(text.Replace("/private" + run.WorkDirectory, "<work>").Replace(run.WorkDirectory, "<work>"), @"(kubectl-config|ca-cert|aws-token|aws-assume|cred-aws|cred-token|kube-cred|script)-[A-Za-z0-9]+", "$1-X");
    }

    private static string Golden(string mode, Template template)
    {
        var sections = File.ReadAllText(Path.Combine(RepositoryRoot(), "tests/Squid.UnitTests/Services/Deployments/Kubernetes/AwsCliPath.golden.txt")).Split("### ", StringSplitOptions.RemoveEmptyEntries);
        var section = sections.Single(s => s.StartsWith($"{mode} {template}\n", StringComparison.Ordinal));

        return section[(section.IndexOf('\n') + 1)..].TrimEnd('\n');
    }

    private static ScriptContext Context(string mode)
    {
        var eks = new KubernetesApiAwsEksConfig { ClusterName = "prod", Region = "us-east-1", UseInstanceRole = mode.StartsWith("instance") };

        if (mode.EndsWith("+ep")) (eks.AssumeRoleArn, eks.AssumeRoleSessionDuration, eks.AssumeRoleExternalId) = ("arn:aws:iam::444455556666:role/eks-admin", "900", "ext-endpoint");

        var endpoint = Endpoint(providerType: KubernetesApiEndpointProviderType.AwsEks, providerConfig: eks);

        return mode.Split('+')[0] switch
        {
            "static" => KubectlContextScriptHarness.Context(AccountType.AmazonWebServicesAccount, new AwsCredentials { AccessKey = "AKIAEXAMPLE1234", SecretKey = "static-secret" }, endpoint),
            "role" => KubectlContextScriptHarness.Context(AccountType.AmazonWebServicesRoleAccount, new AwsRoleCredentials { AccessKey = "AKIAEXAMPLE1234", SecretKey = "static-secret", RoleArn = "arn:aws:iam::111122223333:role/deployer", SessionDuration = "1800", ExternalId = "ext-account" }, endpoint),
            "oidc" => KubectlContextScriptHarness.Context(AccountType.AmazonWebServicesOidcAccount, new AwsOidcCredentials { RoleArn = "arn:aws:iam::1:role/oidc", WebIdentityToken = "jwt" }, endpoint),
            _ => KubectlContextScriptHarness.Context(null, null, endpoint)
        };
    }

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);

        while (directory != null && !File.Exists(Path.Combine(directory.FullName, "Squid.sln"))) directory = directory.Parent;

        return directory?.FullName ?? throw new InvalidOperationException("Squid.sln not found above the test output directory");
    }
}
