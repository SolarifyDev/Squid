using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using Shouldly;
using Squid.Core.Services.DataSeeding;
using Squid.E2ETests.Infrastructure;
using Xunit;

namespace Squid.E2ETests.Routing;

/// <summary>
/// High fidelity: the pilot's three legacy routes over HTTP through the real API host on a fresh, isolated Postgres database, compared
/// byte for byte with what the unmodified controller on main answered to the same requests (captured once and pinned here). Only the
/// deprecation headers this change adds and the per-request <c>X-Correlation-ID</c> value are allowed to differ.
/// </summary>
[Trait("Category", "E2E")]
public class TargetTagLegacyResponsesPinnedE2ETests : IClassFixture<ApiHostE2EFixture<TargetTagLegacyResponsesPinnedE2ETests>>
{
    private const string Tail = "\"msg\":\"Success\",\"code\":200,\"missingPermission\":null,\"suggestedRoles\":null,\"errorKind\":null,\"fieldErrors\":null}";

    private static readonly string[] AddedHeaders = ["Deprecation", "Link"];

    private readonly ApiHostE2EFixture<TargetTagLegacyResponsesPinnedE2ETests> _fixture;

    public TargetTagLegacyResponsesPinnedE2ETests(ApiHostE2EFixture<TargetTagLegacyResponsesPinnedE2ETests> fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task LegacyRoutes_AnswerExactlyWhatMainAnswered()
    {
        var jwt = await RoutingTestUsers.CreateWithRoleAsync(_fixture, BuiltInRoles.SpaceOwner, 1);

        await AssertPinnedAsync(jwt, "GET", "/api/target-tags/list", null, "{\"data\":{\"targetTags\":[]}," + Tail);
        await AssertPinnedAsync(jwt, "POST", "/api/target-tags/create", "{\"name\":\"pinned-tag\"}", "{\"data\":{\"targetTag\":{\"id\":1,\"name\":\"pinned-tag\",\"spaceId\":1}}," + Tail);
        await AssertPinnedAsync(jwt, "GET", "/api/target-tags/list", null, "{\"data\":{\"targetTags\":[{\"id\":1,\"name\":\"pinned-tag\",\"spaceId\":1}]}," + Tail);
        await AssertPinnedAsync(jwt, "POST", "/api/target-tags/delete", "{\"ids\":[1]}", "{\"data\":{\"failIds\":[]}," + Tail);
    }

    private async Task AssertPinnedAsync(string jwt, string method, string path, string body, string expectedBody)
    {
        using var request = new HttpRequestMessage(new HttpMethod(method), path);

        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
        request.Headers.Add("X-Space-Id", "1");

        if (body != null) request.Content = new StringContent(body, Encoding.UTF8, "application/json");

        using var response = await _fixture.Client.SendAsync(request);

        response.StatusCode.ShouldBe(HttpStatusCode.OK, $"{method} {path}");
        (await response.Content.ReadAsStringAsync()).ShouldBe(expectedBody, $"{method} {path}");
        HeadersOf(response).ShouldBe(["Content-Type: application/json; charset=utf-8", "X-Correlation-ID"], $"{method} {path}: headers other than Deprecation/Link must be what main sent");
    }

    private static string[] HeadersOf(HttpResponseMessage response) => response.Headers.Concat(response.Content.Headers).Where(h => !AddedHeaders.Contains(h.Key)).Select(h => h.Key == "X-Correlation-ID" ? h.Key : $"{h.Key}: {string.Join(",", h.Value)}").OrderBy(h => h, StringComparer.Ordinal).ToArray();
}
