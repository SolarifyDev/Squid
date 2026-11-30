using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace Squid.Calamari.Kubernetes.Credentials.Providers.AzureAks;

/// <summary>
/// The kubeconfig AKS hands out, with each user that signs in through Microsoft Entra ID (kubelogin's exec plugin, or the
/// legacy <c>azure</c> auth-provider) switched to squid-calamari's <c>kube-credential</c> for the same server application —
/// what <c>kubelogin convert-kubeconfig</c> does for its own login modes. Clusters, contexts and the current context are
/// kept as AKS wrote them. A kubeconfig without such a user (a local-accounts cluster) is not rewritten.
/// </summary>
public static class AksKubeconfig
{
    public const string EntraIdSignIn = "microsoft-entra-id";
    public const string LocalAccountsSignIn = "local-accounts";
    public const string ExecApiVersion = "client.authentication.k8s.io/v1beta1";

    /// <param name="credentialArgs">The <c>kube-credential</c> arguments naming the identity; each user's <c>--server-id</c> is appended.</param>
    /// <returns>The rewritten kubeconfig, or null when no user signs in through Microsoft Entra ID.</returns>
    public static string SwitchEntraIdUsers(string kubeconfig, string execCommand, IReadOnlyList<string> credentialArgs, string credentialFile)
    {
        var stream = Load(kubeconfig);
        var users = UserEntries(stream).Where(e => e.Children.TryGetValue(new YamlScalarNode("user"), out var user) && user is YamlMappingNode).ToList();
        var rewritten = 0;

        foreach (var entry in users)
        {
            var serverId = EntraIdServerId((YamlMappingNode)entry.Children[new YamlScalarNode("user")]);

            if (serverId == null) continue;

            entry.Children[new YamlScalarNode("user")] = SquidExecUser(execCommand, credentialArgs.Append($"{AzureAksIdentity.ServerIdOption}={serverId}"), credentialFile);
            rewritten++;
        }

        return rewritten == 0 ? null : Save(stream);
    }

    /// <summary>The Entra ID server application a user signs in to, or null when it does not sign in through Entra ID.</summary>
    public static string EntraIdServerId(YamlMappingNode user)
    {
        if (Child(user, "exec") is YamlMappingNode exec && IsKubelogin(Scalar(exec, "command"))) return ServerIdArgument(exec) ?? throw new KubeCredentialException("the AKS kubeconfig signs in through kubelogin but names no --server-id.");

        if (Child(user, "auth-provider") is YamlMappingNode provider && Scalar(provider, "name") == "azure") return (Child(provider, "config") is YamlMappingNode config ? NullIfEmpty(Scalar(config, "apiserver-id")) : null) ?? throw new KubeCredentialException("the AKS kubeconfig signs in through the azure auth-provider but names no apiserver-id.");

        return null;
    }

    private static bool IsKubelogin(string command) => command != null && Path.GetFileNameWithoutExtension(command.Replace('\\', '/')) == "kubelogin";

    // kubelogin get-token ... --server-id <id> (or --server-id=<id>).
    private static string ServerIdArgument(YamlMappingNode exec)
    {
        var args = (Child(exec, "args") as YamlSequenceNode)?.Children.OfType<YamlScalarNode>().Select(a => a.Value).ToList() ?? new List<string>();
        var index = args.IndexOf(AzureAksIdentity.ServerIdOption);

        if (index >= 0 && index + 1 < args.Count && !args[index + 1].StartsWith('-')) return NullIfEmpty(args[index + 1]);

        return NullIfEmpty(args.FirstOrDefault(a => a.StartsWith(AzureAksIdentity.ServerIdOption + "=", StringComparison.Ordinal))?[(AzureAksIdentity.ServerIdOption.Length + 1)..]);
    }

    private static YamlMappingNode SquidExecUser(string execCommand, IEnumerable<string> args, string credentialFile)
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

    private static IEnumerable<YamlMappingNode> UserEntries(YamlStream stream) => (Child((YamlMappingNode)stream.Documents[0].RootNode, "users") as YamlSequenceNode)?.Children.OfType<YamlMappingNode>() ?? Enumerable.Empty<YamlMappingNode>();

    private static YamlStream Load(string kubeconfig)
    {
        try
        {
            var stream = new YamlStream();
            stream.Load(new StringReader(kubeconfig ?? string.Empty));

            return stream.Documents.Count == 1 && stream.Documents[0].RootNode is YamlMappingNode ? stream : throw new KubeCredentialException("Azure Resource Manager answered with a kubeconfig that is not a single YAML mapping.");
        }
        catch (YamlException malformed)
        {
            throw new KubeCredentialException($"Azure Resource Manager answered with a kubeconfig squid-calamari cannot read: {malformed.Message}");
        }
    }

    private static string Save(YamlStream stream)
    {
        using var writer = new StringWriter();
        stream.Save(writer, assignAnchors: false);

        return writer.ToString();
    }

    private static YamlNode Child(YamlMappingNode node, string key) => node.Children.TryGetValue(new YamlScalarNode(key), out var child) ? child : null;

    private static string Scalar(YamlMappingNode node, string key) => (Child(node, key) as YamlScalarNode)?.Value;

    private static YamlScalarNode Quoted(string value) => new(value) { Style = ScalarStyle.DoubleQuoted };

    private static string NullIfEmpty(string value) => string.IsNullOrEmpty(value) ? null : value;
}
