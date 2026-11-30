using Squid.Calamari.Kubernetes.Credentials;
using Squid.Calamari.Kubernetes.Credentials.Providers.AzureAks;
using YamlDotNet.RepresentationModel;
using static Squid.Calamari.Tests.Calamari.Kubernetes.Credentials.AksKubeconfigSamples;

namespace Squid.Calamari.Tests.Calamari.Kubernetes.Credentials;

/// <summary>
/// Switching the Entra ID users of an AKS kubeconfig to <c>squid-calamari kube-credential</c> (what <c>kubelogin
/// convert-kubeconfig</c> does), keeping everything else AKS wrote; and recognising a kubeconfig that needs no switch.
/// </summary>
public class AksKubeconfigTests
{
    private const string Plugin = "/squid/bin/squid-calamari";
    private const string CredentialFile = "/tmp/kube-cred-abc";

    private static readonly string[] CredentialArgs = { "kube-credential", "--provider=azure-aks", "--authority-host=https://login.microsoftonline.com/", "--tenant-id=tenant-1", "--client-id=client-1", "--login=spn" };

    private static string Switch(string kubeconfig) => AksKubeconfig.SwitchEntraIdUsers(kubeconfig, Plugin, CredentialArgs, CredentialFile);

    private static YamlMappingNode Root(string yaml)
    {
        var stream = new YamlStream();
        stream.Load(new StringReader(yaml));

        return (YamlMappingNode)stream.Documents.Single().RootNode;
    }

    private static YamlMappingNode User(string yaml) => (YamlMappingNode)((YamlMappingNode)((YamlSequenceNode)Root(yaml)["users"]).Children.Single())["user"];

    private static YamlMappingNode Exec(string yaml) => (YamlMappingNode)User(yaml)["exec"];

    private static string[] Args(YamlMappingNode exec) => ((YamlSequenceNode)exec["args"]).Children.Cast<YamlScalarNode>().Select(a => a.Value).ToArray();

    [Fact]
    public void EntraIdExec_UserRunsKubeCredential_ForTheSameServerApplication()
    {
        var exec = Exec(Switch(EntraIdExec()));

        ((YamlScalarNode)exec["apiVersion"]).Value.ShouldBe("client.authentication.k8s.io/v1beta1");
        ((YamlScalarNode)exec["command"]).Value.ShouldBe(Plugin);
        Args(exec).ShouldBe(CredentialArgs.Append($"--server-id={ServerId}"));
        ((YamlScalarNode)exec["interactiveMode"]).Value.ShouldBe("Never");
        ((YamlScalarNode)exec["provideClusterInfo"]).Value.ShouldBe("false");

        var env = ((YamlSequenceNode)exec["env"]).Children.Cast<YamlMappingNode>().Single();
        ((YamlScalarNode)env["name"]).Value.ShouldBe("SQUID_KUBE_CREDENTIAL_FILE");
        ((YamlScalarNode)env["value"]).Value.ShouldBe(CredentialFile);

        User(Switch(EntraIdExec())).Children.Keys.Cast<YamlScalarNode>().Select(k => k.Value).ShouldBe(new[] { "exec" }, "nothing of kubelogin's user is kept (no installHint, no devicecode args)");
    }

    [Fact]
    public void EverythingButTheUser_IsKeptAsAksWroteIt()
    {
        var original = Root(EntraIdExec());
        var switched = Root(Switch(EntraIdExec()));

        foreach (var key in new[] { "apiVersion", "clusters", "contexts", "current-context", "kind" })
            switched[key].ToString().ShouldBe(original[key].ToString(), key);

        ((YamlScalarNode)((YamlMappingNode)((YamlSequenceNode)switched["users"]).Children.Single())["name"]).Value.ShouldBe("clusterUser_rg_aks", "the context still points at the user");
    }

    [Fact]
    public void ServerIdWrittenAsOneArgument_IsRead()
    {
        Args(Exec(Switch(EntraIdExec(serverIdArgs: "      - --server-id=11111111-2222-3333-4444-555555555555\n")))).Last().ShouldBe("--server-id=11111111-2222-3333-4444-555555555555");
    }

    [Theory]
    [InlineData("/usr/local/bin/kubelogin")]
    [InlineData("C:\\tools\\kubelogin.exe")]
    public void KubeloginByPath_IsRecognised(string command)
    {
        Args(Exec(Switch(EntraIdExec(command: command)))).Last().ShouldBe($"--server-id={ServerId}");
    }

    [Fact]
    public void LegacyAzureAuthProvider_IsSwitched_WithItsApiServerId()
    {
        var user = User(Switch(LegacyAuthProvider("legacy-server-app")));

        user.Children.Keys.Cast<YamlScalarNode>().Select(k => k.Value).ShouldBe(new[] { "exec" });
        Args((YamlMappingNode)user["exec"]).Last().ShouldBe("--server-id=legacy-server-app");
    }

    [Fact]
    public void LocalAccounts_AreNotSwitched_AndNoneOfTheirSecretsIsReturned()
    {
        Switch(LocalAccounts).ShouldBeNull();
    }

    [Fact]
    public void AnotherExecPlugin_IsNotEntraId()
    {
        Switch(EntraIdExec(command: "/usr/bin/some-other-plugin")).ShouldBeNull();
    }

    [Theory]
    [InlineData("")]
    [InlineData("      - --server-id\n")]
    [InlineData("      - --server-id=\n")]
    public void KubeloginWithoutServerId_IsRefused(string serverIdArgs)
    {
        Should.Throw<KubeCredentialException>(() => Switch(EntraIdExec(serverIdArgs: serverIdArgs))).Message.ShouldBe("the AKS kubeconfig signs in through kubelogin but names no --server-id.");
    }

    [Fact]
    public void AzureAuthProviderWithoutApiServerId_IsRefused()
    {
        Should.Throw<KubeCredentialException>(() => Switch(LegacyAuthProvider(apiServerId: "''"))).Message.ShouldBe("the AKS kubeconfig signs in through the azure auth-provider but names no apiserver-id.");
    }

    [Theory]
    [InlineData("users: [", "Azure Resource Manager answered with a kubeconfig squid-calamari cannot read: ")]
    [InlineData("- just\n- a list\n", "Azure Resource Manager answered with a kubeconfig that is not a single YAML mapping.")]
    [InlineData("", "Azure Resource Manager answered with a kubeconfig that is not a single YAML mapping.")]
    public void Malformed_IsRefused(string kubeconfig, string expectedStart)
    {
        Should.Throw<KubeCredentialException>(() => Switch(kubeconfig)).Message.ShouldStartWith(expectedStart);
    }

    [Theory]
    [InlineData("/opt/Squid Server/bin/squid-calamari", "/tmp/dir with: colon/kube-cred")]
    [InlineData("/squid/bin/squid-calamari", "/tmp/#hash 'quote\" \\back")]
    public void PathsThatNeedQuoting_SurviveTheRoundTrip(string plugin, string credentialFile)
    {
        var exec = Exec(AksKubeconfig.SwitchEntraIdUsers(EntraIdExec(), plugin, CredentialArgs, credentialFile));

        ((YamlScalarNode)exec["command"]).Value.ShouldBe(plugin);
        ((YamlScalarNode)((YamlMappingNode)((YamlSequenceNode)exec["env"]).Children.Single())["value"]).Value.ShouldBe(credentialFile);
    }
}
