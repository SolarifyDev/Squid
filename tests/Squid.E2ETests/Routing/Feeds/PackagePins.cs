using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Shouldly;

namespace Squid.E2ETests.Routing.Feeds;

/// <summary>One legacy request of a built-in feed script: a JSON body, or for a push the package file itself; and what main answered to it.</summary>
public sealed record PackagePin(string Method, string Path, string Json, byte[] File, string Expected)
{
    public static PackagePin Request(string method, string path, string json, string expected) => new(method, path, json, null, expected);

    public static PackagePin Push(string path, byte[] file, string expected) => new("POST", path, null, file, expected);
}

/// <summary>
/// The built-in feed counterpart of <see cref="LegacyResponsePins"/>, in the same <c>{status} [headers] {body}</c> form with the same headers left
/// out and the same timestamps masked, for two things a JSON pin cannot do: a push sends the package file itself as the body, and the facts
/// inspection found in a package are a dictionary whose key order the server does not fix (it comes back from a jsonb column), so the keys of
/// every <c>values</c> object are put in ordinal order on both sides of the comparison.
/// </summary>
public static class PackagePins
{
    private static readonly string[] AddedHeaders = ["Deprecation", "Link"];

    private static readonly Regex TimestampValue = new("\\d{4}-\\d{2}-\\d{2}T\\d{2}:\\d{2}:\\d{2}(\\.\\d+)?(Z|[+-]\\d{2}:\\d{2})", RegexOptions.Compiled);

    private static readonly JsonSerializerOptions Relaxed = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static async Task AssertAsync(HttpClient client, string jwt, int spaceId, IEnumerable<PackagePin> script)
    {
        foreach (var pin in script) (await AnswerAsync(client, jwt, spaceId, pin).ConfigureAwait(false)).ShouldBe(pin.Expected, $"{pin.Method} {pin.Path}");
    }

    private static async Task<string> AnswerAsync(HttpClient client, string jwt, int spaceId, PackagePin pin)
    {
        using var request = new HttpRequestMessage(new HttpMethod(pin.Method), pin.Path) { Content = ContentOf(pin) };

        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
        request.Headers.Add("X-Space-Id", spaceId.ToString());

        using var response = await client.SendAsync(request).ConfigureAwait(false);
        var body = Normalize(await response.Content.ReadAsStringAsync().ConfigureAwait(false));

        return $"{(int)response.StatusCode} [{string.Join(" | ", HeadersOf(response))}] {body}";
    }

    private static HttpContent ContentOf(PackagePin pin)
    {
        if (pin.File != null) return new ByteArrayContent(pin.File);

        return pin.Json == null ? null : new StringContent(pin.Json, Encoding.UTF8, "application/json");
    }

    private static string Normalize(string body) => TimestampValue.Replace(SortValuesKeys(JsonNode.Parse(body)).ToJsonString(Relaxed), LegacyResponsePins.Timestamp);

    private static JsonNode SortValuesKeys(JsonNode node)
    {
        if (node is JsonArray array) foreach (var item in array) SortValuesKeys(item);

        if (node is not JsonObject obj) return node;

        foreach (var (_, value) in obj.ToList()) SortValuesKeys(value);

        if (obj["values"] is JsonObject values) obj["values"] = new JsonObject(values.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => KeyValuePair.Create(p.Key, p.Value?.DeepClone())));

        return node;
    }

    private static string[] HeadersOf(HttpResponseMessage response) => response.Headers.Concat(response.Content.Headers).Where(h => !AddedHeaders.Contains(h.Key)).Select(h => h.Key == "X-Correlation-ID" ? h.Key : $"{h.Key}: {string.Join(",", h.Value)}").OrderBy(h => h, StringComparer.Ordinal).ToArray();
}
