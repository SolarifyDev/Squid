using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace Squid.Calamari.Kubernetes.Credentials.Providers.AzureAks;

/// <summary>
/// Azure Resource Manager's Managed Clusters - List Cluster User Credentials
/// (https://learn.microsoft.com/rest/api/aks/managed-clusters/list-cluster-user-credentials), the call behind
/// <c>az aks get-credentials</c>: a POST that answers with the cluster's kubeconfig, base64-encoded. <c>format=exec</c> asks
/// for the exec-plugin kubeconfig (kubelogin) of an Entra ID cluster, the format the Azure CLI asks for too.
/// </summary>
public sealed class AksManagementClient(HttpClient http)
{
    public const string ApiVersion = "2024-02-01";

    public static Uri ListClusterUserCredentialUri(AksClusterOptions cluster) => new(cluster.ResourceManager, $"subscriptions/{Escape(cluster.SubscriptionId)}/resourceGroups/{Escape(cluster.ResourceGroup)}/providers/Microsoft.ContainerService/managedClusters/{Escape(cluster.ClusterName)}/listClusterUserCredential?api-version={ApiVersion}&format=exec");

    /// <summary>The kubeconfig YAML AKS hands this caller.</summary>
    public async Task<string> ListClusterUserKubeconfigAsync(AksClusterOptions cluster, string resourceManagerToken, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, ListClusterUserCredentialUri(cluster)) { Content = new ByteArrayContent(Array.Empty<byte>()) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", resourceManagerToken);

        using var response = await http.SendAsync(request, ct).ConfigureAwait(false);

        var json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

        if (!response.IsSuccessStatusCode) throw AksManagementException.From((int)response.StatusCode, json);

        return FirstKubeconfig(json);
    }

    // {"kubeconfigs":[{"name":"clusterUser","value":"<base64 kubeconfig>"}]}; the Azure CLI writes the first one.
    private static string FirstKubeconfig(string json)
    {
        try
        {
            var value = JsonDocument.Parse(json).RootElement.GetProperty("kubeconfigs").EnumerateArray().First().GetProperty("value").GetString();

            return Encoding.UTF8.GetString(Convert.FromBase64String(value ?? string.Empty));
        }
        catch (Exception malformed) when (malformed is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            throw new AksManagementException(200, "InvalidResponse", "Azure Resource Manager answered without a kubeconfig (no kubeconfigs[0].value).");
        }
    }

    private static string Escape(string segment) => Uri.EscapeDataString(segment);
}

/// <summary>Azure Resource Manager refused a call: <c>{"error":{"code":"AuthorizationFailed","message":"..."}}</c>.</summary>
public sealed class AksManagementException(int status, string code, string serviceMessage) : Exception($"{code}: {serviceMessage}")
{
    public int Status { get; } = status;

    public string Code { get; } = code;

    public string ServiceMessage { get; } = serviceMessage;

    public static AksManagementException From(int status, string json)
    {
        try
        {
            var error = JsonDocument.Parse(json).RootElement.GetProperty("error");

            return new AksManagementException(status, error.GetProperty("code").GetString(), error.TryGetProperty("message", out var message) ? message.GetString() : string.Empty);
        }
        catch (Exception malformed) when (malformed is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return new AksManagementException(status, $"HTTP {status}", json);
        }
    }
}
