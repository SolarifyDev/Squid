using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;
using Shouldly;

namespace Squid.E2ETests.Routing;

/// <summary>One legacy request of a pinned script and what the unmodified controller on main answered to it: <c>{status} {headers} {body}</c>.</summary>
public sealed record LegacyPin(string Method, string Path, string Body, string Expected);

/// <summary>
/// Replays a script of legacy requests against the hosted API and compares each answer with the one captured from the unmodified controller
/// on main: HTTP status, every header except the deprecation headers a migration adds and the per-request <c>X-Correlation-ID</c> value, and
/// the body byte for byte. Timestamps the server stamps at write time and the sign-ins it issues are the only body values masked.
/// </summary>
public static class LegacyResponsePins
{
    public const string Timestamp = "<timestamp>";
    public const string SignIn = "<sign-in>";

    private static readonly string[] AddedHeaders = ["Deprecation", "Link"];

    private static readonly Regex TimestampValue = new("\\d{4}-\\d{2}-\\d{2}T\\d{2}:\\d{2}:\\d{2}(\\.\\d+)?(Z|[+-]\\d{2}:\\d{2})", RegexOptions.Compiled);
    private static readonly Regex SignInValue = new("eyJ[\\w-]+\\.[\\w-]+\\.[\\w-]+", RegexOptions.Compiled);

    public static async Task AssertAsync(HttpClient client, string jwt, int spaceId, IEnumerable<LegacyPin> script)
    {
        foreach (var pin in script) (await AnswerAsync(client, jwt, spaceId, pin).ConfigureAwait(false)).ShouldBe(pin.Expected, $"{pin.Method} {pin.Path}");
    }

    private static async Task<string> AnswerAsync(HttpClient client, string jwt, int spaceId, LegacyPin pin)
    {
        using var request = new HttpRequestMessage(new HttpMethod(pin.Method), pin.Path);

        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
        request.Headers.Add("X-Space-Id", spaceId.ToString());

        if (pin.Body != null) request.Content = new StringContent(pin.Body, Encoding.UTF8, "application/json");

        using var response = await client.SendAsync(request).ConfigureAwait(false);
        var body = SignInValue.Replace(TimestampValue.Replace(await response.Content.ReadAsStringAsync().ConfigureAwait(false), Timestamp), SignIn);

        return $"{(int)response.StatusCode} [{string.Join(" | ", HeadersOf(response))}] {body}";
    }

    private static string[] HeadersOf(HttpResponseMessage response) => response.Headers.Concat(response.Content.Headers).Where(h => !AddedHeaders.Contains(h.Key)).Select(h => h.Key == "X-Correlation-ID" ? h.Key : $"{h.Key}: {string.Join(",", h.Value)}").OrderBy(h => h, StringComparer.Ordinal).ToArray();
}
