using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Squid.E2ETests.Routing;

/// <summary>One answer of the hosted API: status, raw body (timestamps masked, as the legacy pins mask them), parsed body and headers.</summary>
public sealed record InfrastructureAnswer(HttpStatusCode Status, string Raw, JsonNode Body, HttpResponseHeaders Headers)
{
    public int Code => Body["code"]!.GetValue<int>();

    public JsonNode Data => Body["data"];

    public string Header(string name) => Headers.TryGetValues(name, out var values) ? string.Join(",", values) : null;
}

/// <summary>Sends a request to the hosted API as an infrastructure caller, with its JWT or its API key, in one space (or none).</summary>
public sealed class InfrastructureApi(HttpClient client, InfrastructureCaller caller, bool useApiKey = false)
{
    private static readonly Regex Timestamp = new("\\d{4}-\\d{2}-\\d{2}T\\d{2}:\\d{2}:\\d{2}(\\.\\d+)?(Z|[+-]\\d{2}:\\d{2})", RegexOptions.Compiled);

    public InfrastructureApi WithApiKey() => new(client, caller, useApiKey: true);

    public async Task<InfrastructureAnswer> SendAsync(string method, string path, object body = null, int? spaceId = 1)
    {
        using var request = new HttpRequestMessage(new HttpMethod(method), path);

        Authenticate(request);

        if (spaceId != null) request.Headers.Add("X-Space-Id", spaceId.Value.ToString());

        if (body != null) request.Content = new StringContent(body as string ?? JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");

        using var response = await client.SendAsync(request).ConfigureAwait(false);
        var raw = Timestamp.Replace(await response.Content.ReadAsStringAsync().ConfigureAwait(false), "<timestamp>");

        return new InfrastructureAnswer(response.StatusCode, raw, JsonNode.Parse(raw), response.Headers);
    }

    private void Authenticate(HttpRequestMessage request)
    {
        if (useApiKey) request.Headers.Add("X-API-KEY", caller.ApiKey);
        else request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", caller.Jwt);
    }
}
