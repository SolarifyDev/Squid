using System.Net.Http.Headers;
using System.Text.Json;

namespace Squid.Calamari.Kubernetes.Credentials.Providers.GcpGke;

/// <summary>
/// The Kubernetes Engine API's projects.locations.clusters.get
/// (https://cloud.google.com/kubernetes-engine/docs/reference/rest/v1/projects.locations.clusters/get), the call behind
/// <c>gcloud container clusters get-credentials</c>: the cluster's endpoints and certificate authority.
/// </summary>
public sealed class GkeClusterClient(HttpClient http)
{
    public static Uri ClusterUri(GkeClusterOptions cluster) => new(cluster.ContainerApi, $"v1/projects/{Escape(cluster.Project)}/locations/{Escape(cluster.Location)}/clusters/{Escape(cluster.ClusterName)}");

    public async Task<GkeCluster> GetClusterAsync(GkeClusterOptions cluster, string accessToken, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, ClusterUri(cluster));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

        using var response = await http.SendAsync(request, ct).ConfigureAwait(false);

        var json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

        if (!response.IsSuccessStatusCode) throw GkeApiException.From((int)response.StatusCode, json);

        return GkeCluster.Parse(json);
    }

    private static string Escape(string segment) => Uri.EscapeDataString(segment);
}

/// <param name="Endpoint">The public endpoint (<c>endpoint</c>), an IP address or host.</param>
/// <param name="PrivateEndpoint">The private endpoint of a private cluster (<c>privateClusterConfig.privateEndpoint</c>).</param>
/// <param name="IsPrivateCluster">The cluster has a <c>privateClusterConfig</c>.</param>
/// <param name="CaCertificate">The cluster CA, base64 PEM (<c>masterAuth.clusterCaCertificate</c>).</param>
/// <param name="IpEndpointsDisabled">The control plane is reachable only through its DNS endpoint (<c>controlPlaneEndpointsConfig.ipEndpointsConfig.enabled</c> is false).</param>
public sealed record GkeCluster(string Status, string Endpoint, string PrivateEndpoint, bool IsPrivateCluster, string CaCertificate, bool IpEndpointsDisabled)
{
    public static GkeCluster Parse(string json)
    {
        try
        {
            var root = JsonDocument.Parse(json).RootElement;

            if (root.ValueKind != JsonValueKind.Object) throw new JsonException();

            return new GkeCluster(Text(root, "status"), Text(root, "endpoint"), Text(Child(root, "privateClusterConfig"), "privateEndpoint"), Child(root, "privateClusterConfig").ValueKind == JsonValueKind.Object, Text(Child(root, "masterAuth"), "clusterCaCertificate"), IpEndpointsEnabled(root) == false);
        }
        catch (JsonException)
        {
            throw new GkeApiException(200, "InvalidResponse", null, "the Kubernetes Engine API answered with a cluster that is not a JSON object.");
        }
    }

    private static bool? IpEndpointsEnabled(JsonElement root) => Child(Child(root, "controlPlaneEndpointsConfig"), "ipEndpointsConfig") is { ValueKind: JsonValueKind.Object } config && config.TryGetProperty("enabled", out var enabled) && enabled.ValueKind is JsonValueKind.True or JsonValueKind.False ? enabled.GetBoolean() : null;

    private static JsonElement Child(JsonElement node, string name) => node.ValueKind == JsonValueKind.Object && node.TryGetProperty(name, out var child) ? child : default;

    private static string Text(JsonElement node, string name) => Child(node, name) is { ValueKind: JsonValueKind.String } value && value.GetString() is { Length: > 0 } text ? text : null;
}

/// <summary>
/// The Kubernetes Engine API refused a call: <c>{"error":{"code":403,"message":"...","status":"PERMISSION_DENIED","details":[{"reason":"SERVICE_DISABLED"}]}}</c>.
/// <see cref="Code"/> is the status (or <c>HTTP n</c>), <see cref="Reason"/> the first ErrorInfo reason, if any.
/// </summary>
public sealed class GkeApiException(int status, string code, string reason, string serviceMessage) : Exception($"{code}: {serviceMessage}")
{
    public int Status { get; } = status;

    public string Code { get; } = code;

    public string Reason { get; } = reason;

    public string ServiceMessage { get; } = serviceMessage;

    public static GkeApiException From(int status, string json)
    {
        try
        {
            var error = JsonDocument.Parse(json).RootElement.GetProperty("error");
            var reason = error.TryGetProperty("details", out var details) && details.ValueKind == JsonValueKind.Array ? details.EnumerateArray().Select(d => d.ValueKind == JsonValueKind.Object && d.TryGetProperty("reason", out var r) ? r.GetString() : null).FirstOrDefault(r => r != null) : null;

            return new GkeApiException(status, error.TryGetProperty("status", out var code) ? code.GetString() : $"HTTP {status}", reason, error.TryGetProperty("message", out var message) ? message.GetString() : string.Empty);
        }
        catch (Exception malformed) when (malformed is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return new GkeApiException(status, $"HTTP {status}", null, json);
        }
    }
}
