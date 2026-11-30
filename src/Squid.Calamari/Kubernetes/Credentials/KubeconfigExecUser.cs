using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace Squid.Calamari.Kubernetes.Credentials;

/// <summary>
/// The kubeconfig user a <c>kube-cluster</c> provider writes: kubectl runs squid-calamari's <c>kube-credential</c> with the
/// given arguments, naming only the credential file (<c>SQUID_KUBE_CREDENTIAL_FILE</c>) in its environment, never asking
/// the user anything, without the cluster's info on stdin. Values are double-quoted so none is read as another YAML type.
/// </summary>
public static class KubeconfigExecUser
{
    public const string ExecApiVersion = "client.authentication.k8s.io/v1beta1";

    public static YamlMappingNode Node(string execCommand, IEnumerable<string> args, string credentialFile)
    {
        var env = new YamlMappingNode { { "name", Quoted(KubeCredentialRequest.CredentialFileVariable) }, { "value", Quoted(credentialFile) } };
        var exec = new YamlMappingNode
        {
            { "apiVersion", Quoted(ExecApiVersion) },
            { "command", Quoted(execCommand) },
            { "args", new YamlSequenceNode(args.Select(a => (YamlNode)Quoted(a))) },
            { "env", new YamlSequenceNode(env) },
            { "interactiveMode", "Never" },
            { "provideClusterInfo", "false" }
        };

        return new YamlMappingNode { { "exec", exec } };
    }

    public static YamlScalarNode Quoted(string value) => new(value) { Style = ScalarStyle.DoubleQuoted };
}
