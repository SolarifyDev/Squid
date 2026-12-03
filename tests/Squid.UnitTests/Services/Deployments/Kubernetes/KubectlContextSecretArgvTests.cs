using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using Squid.Core.Services.DeploymentExecution.Transport;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Account;
using Squid.Message.Models.Deployments.Machine;
using static Squid.UnitTests.Services.Deployments.Kubernetes.KubectlContextScriptHarness;

namespace Squid.UnitTests.Services.Deployments.Kubernetes;

/// <summary>
/// S-11: a secret on a process's command line is readable by every other process on the host (ps, /proc/pid/cmdline).
/// Every credential the kubectl-context templates handle must reach the kubeconfig (or the AWS CLI) without ever being
/// an argument. The harness stubs record the arguments of every tool the script runs (kubectl, aws, az, gcloud, ...), so
/// a secret in any of those lines is a leak; and the kubeconfig the script leaves must still carry the secret, read back
/// by real kubectl, so nothing was dropped. Needs a real kubectl for `kubectl config` (as the other kubeconfig tests do).
/// </summary>
[Collection(Squid.UnitTests.Support.KubectlContextScriptCollection.Name)]
public class KubectlContextSecretArgvTests
{
    private const string Token = "tok-S11-LEAK-MARKER";
    private const string Password = "pw-S11-LEAK-MARKER";
    private const string AccessKey = "AKIAS11LEAKMARKER";
    private const string SecretKey = "sk-S11-LEAK-MARKER";
    private const string AccountExternalId = "ext-account-S11-LEAK";
    private const string EndpointExternalId = "ext-endpoint-S11-LEAK";

    public static IEnumerable<object[]> Cases() => new[] { "token", "token-awkward", "token-control", "token-utf8", "basic", "aws-static", "aws-static+ep", "aws-role", "aws-role+ep" }.SelectMany(m => new[] { new object[] { m, Template.Context }, new object[] { m, Template.Setup } });

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task NoSecret_ReachesAnyArgument_AndTheKubeconfigStillCarriesIt(string mode, Template template)
    {
        if (OperatingSystem.IsWindows()) return;

        using var run = new KubectlContextScriptHarness();
        run.UseRealKubectlForConfig();

        await run.RunAsync(Render(template, ContextFor(mode), template == Template.Context ? "kubectl config view --raw -o json" : "true", credentialPlugin: null));

        run.ExitCode.ShouldBe(0, run.Diagnostics());

        foreach (var secret in SecretsOf(mode))
            run.Calls.Where(c => IsArgv(c) && c.Contains(secret)).ShouldBeEmpty($"{secret} must never be an argument of any process:\n{run.Diagnostics()}");

        KubeconfigUser(run, template).ShouldBe(ExpectedUser(mode), run.Diagnostics());
        AssertExternalIdsReachedTheAwsCliThroughItsInputFile(run, mode);
        AssertSameUserAsTheOldArgvFlow(run, template, mode);
    }

    // The AWS CLI still gets each external id, from the file named in --cli-input-json (the stub logs what that file held).
    internal static void AssertExternalIdsReachedTheAwsCliThroughItsInputFile(KubectlContextScriptHarness run, string mode)
    {
        if (mode.StartsWith("aws-role")) run.Calls.ShouldContain($"aws-input {{\"ExternalId\": \"{AccountExternalId}\"}}", run.Diagnostics());
        if (mode.EndsWith("+ep")) run.Calls.ShouldContain($"aws-input {{\"ExternalId\": \"{EndpointExternalId}\"}}", run.Diagnostics());
    }

    // The stubs also log what they saw besides their arguments (environment, the --cli-input-json file's content): not argv.
    internal static bool IsArgv(string call) => !call.StartsWith("aws-input ") && !call.StartsWith("aws-env ");

    internal static string[] SecretsOf(string mode) => mode switch
    {
        "token" => new[] { Token },
        "token-awkward" => new[] { AwkwardToken },
        "token-control" => new[] { "line1", "line2" },
        "token-utf8" => new[] { Utf8Token },
        "basic" => new[] { Password },
        _ => new[] { SecretKey, AccessKey, AccountExternalId, EndpointExternalId, "assumed-secret", "assumed-session", "ASIAASSUMED" }.Where(s => Reachable(mode, s)).ToArray()
    };

    // Which of the AWS secrets a mode involves (the stub aws answers assume-role with the assumed-* values).
    internal static bool Reachable(string mode, string secret) => secret switch
    {
        AccountExternalId => mode.StartsWith("aws-role"),
        EndpointExternalId => mode.EndsWith("+ep"),
        "assumed-secret" or "assumed-session" or "ASIAASSUMED" => mode.StartsWith("aws-role") || mode.EndsWith("+ep"),
        _ => true
    };

    // Non-ASCII text: accents, CJK and an emoji (a surrogate pair in UTF-16), with a & and backslash for bash 5.2's replacement rules.
    private const string Utf8Token = "t\u00f6k-\u00f1-\u65e5\u672c\u8a9e-\U0001F600-&-\\-end";

    // A newline in the middle, a tab, a carriage return and control characters: all must survive as one token.
    // (DEL is not included: kubectl itself cannot write a kubeconfig holding one, before or after this change.)
    private const string ControlToken = "line1\nline2\t\r\u0001\u001b-end";

    private const string AwkwardToken = "a\"b\\c&d$e`f 'g' #h: {i}";

    internal static ScriptContext ContextFor(string mode)
    {
        var eks = new KubernetesApiAwsEksConfig { ClusterName = "prod", Region = "us-east-1" };

        if (mode.EndsWith("+ep")) (eks.AssumeRoleArn, eks.AssumeRoleSessionDuration, eks.AssumeRoleExternalId) = ("arn:aws:iam::444455556666:role/eks-admin", "900", EndpointExternalId);

        var aws = Endpoint(providerType: KubernetesApiEndpointProviderType.AwsEks, providerConfig: eks);

        return mode.Split('+')[0] switch
        {
            "token" => Context(AccountType.Token, new TokenCredentials { Token = Token }),
            "token-awkward" => Context(AccountType.Token, new TokenCredentials { Token = AwkwardToken }),
            "token-control" => Context(AccountType.Token, new TokenCredentials { Token = ControlToken }),
            "token-utf8" => Context(AccountType.Token, new TokenCredentials { Token = Utf8Token }),
            "basic" => Context(AccountType.UsernamePassword, new UsernamePasswordCredentials { Username = "admin", Password = Password }),
            "aws-static" => Context(AccountType.AmazonWebServicesAccount, new AwsCredentials { AccessKey = AccessKey, SecretKey = SecretKey }, aws),
            _ => Context(AccountType.AmazonWebServicesRoleAccount, new AwsRoleCredentials { AccessKey = AccessKey, SecretKey = SecretKey, RoleArn = "arn:aws:iam::111122223333:role/deployer", SessionDuration = "1800", ExternalId = AccountExternalId }, aws)
        };
    }

    // What the kubeconfig's user must hold, as the old `kubectl config set-credentials ... --token=...` wrote it.
    internal static string ExpectedUser(string mode) => mode switch
    {
        "token" => $"token={Token}",
        "token-awkward" => $"token={AwkwardToken}",
        "token-control" => $"token={ControlToken}",
        "token-utf8" => $"token={Utf8Token}",
        "basic" => $"username=admin;password={Password}",
        "aws-static" or "aws-static+ep" => $"env=AWS_ACCESS_KEY_ID:{(mode.EndsWith("+ep") ? "ASIAASSUMED" : AccessKey)},AWS_SECRET_ACCESS_KEY:{(mode.EndsWith("+ep") ? "assumed-secret" : SecretKey)},AWS_SESSION_TOKEN:{(mode.EndsWith("+ep") ? "assumed-session" : "")}",
        _ => "env=AWS_ACCESS_KEY_ID:ASIAASSUMED,AWS_SECRET_ACCESS_KEY:assumed-secret,AWS_SESSION_TOKEN:assumed-session"
    };

    internal static string KubeconfigUser(KubectlContextScriptHarness run, Template template)
    {
        var json = template == Template.Context ? run.Stdout[run.Stdout.IndexOf('{')..] : ReadSetupKubeconfig(run);
        var user = JsonDocument.Parse(json).RootElement.GetProperty("users")[0].GetProperty("user");

        if (user.TryGetProperty("token", out var token)) return $"token={token.GetString()}";
        if (user.TryGetProperty("password", out var password)) return $"username={user.GetProperty("username").GetString()};password={password.GetString()}";

        return "env=" + string.Join(",", user.GetProperty("exec").GetProperty("env").EnumerateArray().Select(e => $"{e.GetProperty("name").GetString()}:{e.GetProperty("value").GetString()}").OrderBy(e => e, StringComparer.Ordinal));
    }

    // The old scripts handed the secrets to `kubectl config set-credentials` as arguments. Run exactly that with real kubectl: the
    // user it writes must be, field for field, the user the new scripts leave in the kubeconfig.
    internal static void AssertSameUserAsTheOldArgvFlow(KubectlContextScriptHarness run, Template template, string mode)
    {
        var oldArgs = OldFlowArguments(mode);

        if (oldArgs == null) return;

        var kubeconfig = Path.Combine(run.WorkDirectory, $"old-flow-{Guid.NewGuid():N}");
        var kubectl = run.StubEnvironment["STUB_REAL_KUBECTL"];

        RunKubectl(kubectl, kubeconfig, new[] { "config", "set-credentials", "squid-user" }.Concat(oldArgs));

        var oldUser = JsonNode.Parse(RunKubectl(kubectl, kubeconfig, new[] { "config", "view", "--raw", "-o", "json" }))!["users"]![0]!["user"]!;
        var json = template == Template.Context ? run.Stdout[run.Stdout.IndexOf('{')..] : ReadSetupKubeconfig(run);
        var newUser = JsonNode.Parse(json)!["users"]![0]!["user"]!;

        JsonNode.DeepEquals(SortedEnv(newUser), SortedEnv(oldUser)).ShouldBeTrue($"old flow:\n{oldUser}\nnew flow:\n{newUser}");
    }

    // kubectl writes an exec user's env from a map, in a different order on every run: compare it as a set.
    internal static JsonNode SortedEnv(JsonNode user)
    {
        var copy = JsonNode.Parse(user.ToJsonString())!;

        if (copy["exec"]?["env"] is JsonArray env)
            copy["exec"]!["env"] = new JsonArray(env.Select(e => JsonNode.Parse(e!.ToJsonString())).OrderBy(e => e!["name"]!.GetValue<string>(), StringComparer.Ordinal).ToArray());

        return copy;
    }

    internal static string[] OldFlowArguments(string mode) => mode switch
    {
        "token" => new[] { $"--token={Token}" },
        "token-awkward" => new[] { $"--token={AwkwardToken}" },
        "token-control" => new[] { $"--token={ControlToken}" },
        "token-utf8" => new[] { $"--token={Utf8Token}" },
        "basic" => new[] { "--username=admin", $"--password={Password}" },
        "aws-static" => new[] { "--exec-api-version=client.authentication.k8s.io/v1beta1", "--exec-command=aws", "--exec-arg=eks", "--exec-arg=get-token", "--exec-arg=--cluster-name", "--exec-arg=prod", "--exec-arg=--region", "--exec-arg=us-east-1", $"--exec-env=AWS_ACCESS_KEY_ID={AccessKey}", $"--exec-env=AWS_SECRET_ACCESS_KEY={SecretKey}", "--exec-env=AWS_SESSION_TOKEN=" },
        _ => null
    };

    internal static string RunKubectl(string kubectl, string kubeconfig, IEnumerable<string> arguments)
    {
        var start = new System.Diagnostics.ProcessStartInfo(kubectl) { RedirectStandardOutput = true, UseShellExecute = false };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        start.Environment["KUBECONFIG"] = kubeconfig;

        using var process = System.Diagnostics.Process.Start(start)!;
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();

        return output;
    }

    // The Setup template leaves the kubeconfig for the user script: ask real kubectl for it as JSON.
    internal static string ReadSetupKubeconfig(KubectlContextScriptHarness run)
    {
        var path = run.Stdout.Split('\n').Single(l => l.StartsWith("SQUID_KUBECONFIG=")).Substring("SQUID_KUBECONFIG=".Length).Replace("<work>", run.WorkDirectory);
        var start = new System.Diagnostics.ProcessStartInfo(run.StubEnvironment["STUB_REAL_KUBECTL"], "config view --raw -o json") { RedirectStandardOutput = true, UseShellExecute = false };
        start.Environment["KUBECONFIG"] = path;

        using var process = System.Diagnostics.Process.Start(start)!;
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();

        return output;
    }

    [Theory]
    [InlineData(Template.Context)]
    [InlineData(Template.Setup)]
    public async Task Kubeconfig_StaysOwnerOnly_AndTheSecretFilesAreGone(Template template)
    {
        if (OperatingSystem.IsWindows()) return;

        using var run = new KubectlContextScriptHarness();
        run.UseRealKubectlForConfig();

        await run.RunAsync(Render(template, ContextFor("aws-role+ep"), "true", credentialPlugin: null));

        run.ExitCode.ShouldBe(0, run.Diagnostics());
        Directory.GetFiles(run.WorkDirectory, "aws-assume-*").ShouldBeEmpty("the AWS CLI input file holding the external id must be removed");

        if (template == Template.Setup)
        {
            var kubeconfig = Directory.GetFiles(run.WorkDirectory, "kubectl-config-*").Single();
            File.GetUnixFileMode(kubeconfig).ShouldBe(UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }
}
