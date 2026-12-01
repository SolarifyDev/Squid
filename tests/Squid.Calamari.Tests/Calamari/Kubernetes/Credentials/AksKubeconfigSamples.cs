namespace Squid.Calamari.Tests.Calamari.Kubernetes.Credentials;

/// <summary>
/// Kubeconfigs in the shapes Azure Resource Manager's List Cluster User Credentials returns: an Entra ID cluster in the exec
/// format (kubelogin, the format <c>az aks get-credentials</c> asks for), the legacy <c>azure</c> auth-provider format, and
/// a local-accounts cluster (client certificate and token).
/// </summary>
public static class AksKubeconfigSamples
{
    public const string ServerId = "6dae42f8-4368-4678-94ff-3960e28e3630";

    public static string EntraIdExec(string server = "https://aks-dns-abc123.hcp.eastus.azmk8s.io:443", string caData = "LS0tLS1CRUdJTiBDRVJUSUZJQ0FURS0tLS0tCk1JSUM=", string serverIdArgs = "      - --server-id\n      - 6dae42f8-4368-4678-94ff-3960e28e3630\n", string command = "kubelogin") => $"""
        apiVersion: v1
        clusters:
        - cluster:
            certificate-authority-data: {caData}
            server: {server}
          name: aks
        contexts:
        - context:
            cluster: aks
            user: clusterUser_rg_aks
          name: aks
        current-context: aks
        kind: Config
        users:
        - name: clusterUser_rg_aks
          user:
            exec:
              apiVersion: client.authentication.k8s.io/v1beta1
              args:
              - get-token
              - --environment
              - AzurePublicCloud
        {serverIdArgs.TrimEnd('\n')}
              - --client-id
              - 80faf920-1908-4b52-b5ef-a8e7bedfc67a
              - --tenant-id
              - 72f988bf-86f1-41af-91ab-2d7cd011db47
              - --login
              - devicecode
              command: {command}
              env: null
              installHint: kubelogin is not installed which is required to connect to AAD enabled cluster.
              provideClusterInfo: false

        """;

    public static string LegacyAuthProvider(string apiServerId = ServerId) => $"""
        apiVersion: v1
        clusters:
        - cluster:
            certificate-authority-data: LS0tLS1CRUdJTiBDRVJUSUZJQ0FURS0tLS0tCk1JSUM=
            server: https://aks-dns-abc123.hcp.eastus.azmk8s.io:443
          name: aks
        contexts:
        - context:
            cluster: aks
            user: clusterUser_rg_aks
          name: aks
        current-context: aks
        kind: Config
        users:
        - name: clusterUser_rg_aks
          user:
            auth-provider:
              config:
                apiserver-id: {apiServerId}
                client-id: 80faf920-1908-4b52-b5ef-a8e7bedfc67a
                config-mode: '1'
                environment: AzurePublicCloud
                tenant-id: 72f988bf-86f1-41af-91ab-2d7cd011db47
              name: azure

        """;

    public const string LocalAccountsClientKey = "LOCAL-ACCOUNT-PRIVATE-KEY-DATA";

    public const string LocalAccounts = $"""
        apiVersion: v1
        clusters:
        - cluster:
            certificate-authority-data: LS0tLS1CRUdJTiBDRVJUSUZJQ0FURS0tLS0tCk1JSUM=
            server: https://aks-dns-abc123.hcp.eastus.azmk8s.io:443
          name: aks
        contexts:
        - context:
            cluster: aks
            user: clusterUser_rg_aks
          name: aks
        current-context: aks
        kind: Config
        users:
        - name: clusterUser_rg_aks
          user:
            client-certificate-data: LS0tLS1CRUdJTiBDRVJUSUZJQ0FURS0tLS0t
            client-key-data: {LocalAccountsClientKey}
            token: local-account-token

        """;

    public static string ArmResponse(string kubeconfig) => $$"""{"kubeconfigs":[{"name":"clusterUser","value":"{{Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(kubeconfig))}}"}]}""";
}
