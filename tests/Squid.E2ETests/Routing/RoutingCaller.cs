using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Squid.E2ETests.Routing;

public enum Credential { Jwt, ApiKey }

/// <summary>What the hosted API answered: HTTP status, raw body, parsed envelope and headers.</summary>
public sealed record RoutingAnswer(HttpStatusCode Status, string Raw, JsonNode Body, HttpResponseHeaders Headers)
{
    public int Code => Body?["code"]?.GetValue<int>() ?? 0;

    public JsonNode Data => Body?["data"];

    public string Header(string name) => Headers.TryGetValues(name, out var values) ? string.Join(",", values) : null;

    /// <summary>The envelope without its <c>code</c> and <c>msg</c>, for comparing a legacy and a canonical answer whose statuses differ by design.</summary>
    public string WithoutStatus()
    {
        var clone = Body!.DeepClone().AsObject();

        clone.Remove("code");
        clone.Remove("msg");

        return clone.ToJsonString();
    }
}

/// <summary>A user that calls the hosted API with its JWT or its API key, in a space sent as <c>X-Space-Id</c>.</summary>
public sealed record RoutingCaller(string Jwt, string ApiKey)
{
    public Task<RoutingAnswer> SendAsync(HttpClient client, Credential credential, HttpMethod method, string path, object body = null, int? spaceId = 1) => SendContentAsync(client, credential, method, path, ToJson(body), spaceId);

    /// <summary>Sends <paramref name="content"/> as it is, e.g. a package file pushed as the raw body.</summary>
    public async Task<RoutingAnswer> SendContentAsync(HttpClient client, Credential credential, HttpMethod method, string path, HttpContent content, int? spaceId = 1)
    {
        using var request = new HttpRequestMessage(method, path) { Content = content };

        if (credential == Credential.Jwt) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Jwt);
        else request.Headers.Add("X-API-KEY", ApiKey);

        if (spaceId != null) request.Headers.Add("X-Space-Id", spaceId.ToString());

        using var response = await client.SendAsync(request).ConfigureAwait(false);
        var raw = await response.Content.ReadAsStringAsync().ConfigureAwait(false);

        return new RoutingAnswer(response.StatusCode, raw, string.IsNullOrEmpty(raw) ? null : JsonNode.Parse(raw), response.Headers);
    }

    private static HttpContent ToJson(object body) => body == null ? null : new StringContent(body as string ?? JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
}
