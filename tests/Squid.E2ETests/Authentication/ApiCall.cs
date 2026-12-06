using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Shouldly;
using Squid.Message.Response;

namespace Squid.E2ETests.Authentication;

/// <summary>One request to the hosted API with whichever credentials, client name and space a test needs.</summary>
public sealed record ApiCall(HttpMethod Method, string Path)
{
    public const string ApiKeyHeader = "X-API-KEY";

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public string Jwt { get; init; }

    public string ApiKey { get; init; }

    /// <summary>An API key sent as <c>Authorization: Bearer</c> instead of in <c>X-API-KEY</c>.</summary>
    public string BearerApiKey { get; init; }

    public string UserAgent { get; init; }

    public int? SpaceId { get; init; }

    public object Body { get; init; }

    public string IdempotencyKey { get; init; }

    public HttpRequestMessage ToRequest()
    {
        var request = new HttpRequestMessage(Method, Path);

        if (Body != null) request.Content = JsonContent.Create(Body, options: Json);
        if (Jwt != null) request.Headers.Authorization = new AuthenticationHeaderValue(JwtBearerDefaults.AuthenticationScheme, Jwt);
        if (ApiKey != null) request.Headers.Add(ApiKeyHeader, ApiKey);
        if (BearerApiKey != null) request.Headers.Authorization = new AuthenticationHeaderValue(JwtBearerDefaults.AuthenticationScheme, BearerApiKey);
        if (UserAgent != null) request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
        if (SpaceId != null) request.Headers.Add("X-Space-Id", SpaceId.Value.ToString());
        if (IdempotencyKey != null) request.Headers.TryAddWithoutValidation("Idempotency-Key", IdempotencyKey);

        return request;
    }

    public async Task<SquidResponse<T>> SendAsync<T>(HttpClient client)
    {
        using var response = await client.SendAsync(ToRequest()).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);

        response.IsSuccessStatusCode.ShouldBeTrue(customMessage: $"{Method} {Path}: HTTP {(int)response.StatusCode}, body: {body}");

        return JsonSerializer.Deserialize<SquidResponse<T>>(body, Json);
    }
}
