using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Squid.E2ETests.Routing;

/// <summary>What one HTTP call answered: status, raw body, parsed body and headers.</summary>
public sealed record DeliveryResponse(HttpStatusCode Status, string Raw, JsonNode Body, HttpResponseHeaders Headers)
{
    public int Code => Body?["code"]?.GetValue<int>() ?? 0;

    public JsonNode Data => Body?["data"];

    public string Header(string name) => Headers.TryGetValues(name, out var values) ? string.Join(",", values) : null;
}

/// <summary>Sends one request as a <see cref="DeliveryCaller"/> with the chosen credential, in a space (the <c>X-Space-Id</c> header) or with no space header.</summary>
public sealed class DeliveryApi(HttpClient client)
{
    public async Task<DeliveryResponse> SendAsync(DeliveryCaller caller, Credential credential, int? spaceId, HttpMethod method, string path, object body = null)
    {
        using var request = new HttpRequestMessage(method, path);

        Authenticate(request, caller, credential);

        if (spaceId != null) request.Headers.Add("X-Space-Id", spaceId.ToString());

        if (body is byte[] file) request.Content = new ByteArrayContent(file);
        else if (body != null) request.Content = new StringContent(body as string ?? JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");

        using var response = await client.SendAsync(request).ConfigureAwait(false);
        var raw = await response.Content.ReadAsStringAsync().ConfigureAwait(false);

        return new DeliveryResponse(response.StatusCode, raw, string.IsNullOrEmpty(raw) ? null : JsonNode.Parse(raw), response.Headers);
    }

    public Task<DeliveryResponse> GetAsync(DeliveryCaller caller, string path, int? spaceId = 1) => SendAsync(caller, Credential.Jwt, spaceId, HttpMethod.Get, path);

    public Task<DeliveryResponse> PostAsync(DeliveryCaller caller, string path, object body = null, int? spaceId = 1) => SendAsync(caller, Credential.Jwt, spaceId, HttpMethod.Post, path, body);

    private static void Authenticate(HttpRequestMessage request, DeliveryCaller caller, Credential credential)
    {
        if (credential == Credential.ApiKey) request.Headers.Add("X-API-KEY", caller.ApiKey);
        else request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", caller.Jwt);
    }
}
