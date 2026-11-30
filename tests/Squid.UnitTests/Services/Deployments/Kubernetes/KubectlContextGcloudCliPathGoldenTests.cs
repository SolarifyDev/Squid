using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using Squid.Core.Services.DeploymentExecution.Transport;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Account;
using Squid.Message.Models.Deployments.Machine;
using static Squid.UnitTests.Services.Deployments.Kubernetes.KubectlContextScriptHarness;

namespace Squid.UnitTests.Services.Deployments.Kubernetes;

/// <summary>
/// Non-breaking proof for GKE wherever squid-calamari does not sign in: every Google Cloud mode (zonal, regional, both,
/// internal IP; gcloud or gke-gcloud-auth-plugin missing; an empty key; keys squid-calamari leaves to gcloud — workload
/// identity federation, a token endpoint outside Google, another universe), in both bash templates, runs exactly as it
/// did before native GKE tokens — the same gcloud / kubectl calls with the same arguments and the same output.
/// GcloudCliPath.golden.txt was captured by running the templates of the commit before native GKE tokens (73c29ac0)
/// through this harness with these inputs; it must only change when the gcloud path is changed on purpose.
/// </summary>
[Collection(Squid.UnitTests.Support.KubectlContextScriptCollection.Name)]
public class KubectlContextGcloudCliPathGoldenTests
{
    public static readonly string[] Modes = { "zone", "region", "both", "internal", "nogcloud", "noplugin", "emptykey", "external", "foreign-token-uri", "universe" };

    /// <summary>The modes whose key squid-calamari would sign with; the others keep gcloud whether it ships or not.</summary>
    public static readonly string[] NativeModes = { "zone", "region", "both", "internal", "nogcloud", "noplugin" };

    public static IEnumerable<object[]> Cases() => Modes.SelectMany(m => new[] { new object[] { m, Template.Context }, new object[] { m, Template.Setup } });

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task WithoutSquidCalamari_EveryGoogleCloudMode_RunsExactlyAsBefore(string mode, Template template)
    {
        if (OperatingSystem.IsWindows()) return;

        using var run = Arrange(mode);

        await run.RunAsync(Render(template, Context(mode), "kubectl get --raw /api", credentialPlugin: null));

        Normalize(run).TrimEnd('\n').ShouldBe(Golden(mode, template));
    }

    internal static KubectlContextScriptHarness Arrange(string mode)
    {
        var run = new KubectlContextScriptHarness();

        if (mode == "nogcloud") run.HideTool("gcloud");
        if (mode == "noplugin") run.HideTool("gke-gcloud-auth-plugin");

        return run;
    }

    internal static string Normalize(KubectlContextScriptHarness run)
    {
        var text = $"exit={run.ExitCode}\n" + string.Join("\n", run.Calls) + "\n--stdout--\n" + run.Stdout + "--stderr--\n" + run.Stderr;

        return Regex.Replace(text.Replace("/private" + run.WorkDirectory, "<work>").Replace(run.WorkDirectory, "<work>"), @"(kubectl-config|gcloud|gcp-key|kube-cred|script)-[A-Za-z0-9]{6,}", "$1-X");
    }

    internal static string Golden(string mode, Template template)
    {
        var sections = File.ReadAllText(GoldenPath()).Split("### ", StringSplitOptions.RemoveEmptyEntries);
        var section = sections.Single(s => s.StartsWith($"{mode} {template}\n", StringComparison.Ordinal));

        return section[(section.IndexOf('\n') + 1)..].TrimEnd('\n');
    }

    internal static string GoldenPath() => Path.Combine(RepositoryRoot(), "tests/Squid.UnitTests/Services/Deployments/Kubernetes/GcloudCliPath.golden.txt");

    internal static ScriptContext Context(string mode) => KubectlContextScriptHarness.Context(AccountType.GoogleCloudAccount, new GcpCredentials { JsonKey = Key(mode) }, Endpoint(clusterUrl: "", providerType: KubernetesApiEndpointProviderType.GcpGke, providerConfig: Gke(mode)));

    internal static KubernetesApiGcpGkeConfig Gke(string mode) => new()
    {
        ClusterName = "gke",
        Project = "proj",
        Zone = mode is "region" ? null : "europe-west1-b",
        Region = mode is "region" or "both" ? "europe-west1" : null,
        UseClusterInternalIp = mode == "internal" ? "True" : "False"
    };

    /// <summary>The account's JSON key for a mode: a service account key (its private key is never parsed on these paths) or another credential type.</summary>
    internal static string Key(string mode) => mode switch
    {
        "emptykey" => "",
        "external" => JsonSerializer.Serialize(new Dictionary<string, object> { ["type"] = "external_account", ["audience"] = "//iam.googleapis.com/projects/1/locations/global/workloadIdentityPools/p/providers/github", ["subject_token_type"] = "urn:ietf:params:oauth:token-type:jwt", ["token_url"] = "https://sts.googleapis.com/v1/token", ["credential_source"] = new Dictionary<string, string> { ["file"] = "/var/run/token" } }),
        "foreign-token-uri" => ServiceAccountKey(tokenUri: "https://oauth2.example.com/token"),
        "universe" => ServiceAccountKey(universeDomain: "s3nsapis.fr"),
        _ => ServiceAccountKey()
    };

    internal static string ServiceAccountKey(string tokenUri = "https://oauth2.googleapis.com/token", string universeDomain = "googleapis.com") => JsonSerializer.Serialize(new Dictionary<string, string>
    {
        ["type"] = "service_account",
        ["project_id"] = "proj",
        ["private_key_id"] = "0123456789abcdef",
        ["private_key"] = "-----BEGIN PRIVATE KEY-----\nNOT-A-REAL-KEY\n-----END PRIVATE KEY-----\n",
        ["client_email"] = "deployer@proj.iam.gserviceaccount.com",
        ["client_id"] = "100000000000000000001",
        ["auth_uri"] = "https://accounts.google.com/o/oauth2/auth",
        ["token_uri"] = tokenUri,
        ["universe_domain"] = universeDomain
    });

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);

        while (directory != null && !File.Exists(Path.Combine(directory.FullName, "Squid.sln"))) directory = directory.Parent;

        return directory?.FullName ?? throw new InvalidOperationException("Squid.sln not found above the test output directory");
    }
}
