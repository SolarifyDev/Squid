using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Shouldly;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DataSeeding;
using Squid.Core.Services.TargetTags;
using Squid.E2ETests.Infrastructure;
using Xunit;

namespace Squid.E2ETests.Routing;

/// <summary>
/// High fidelity: the pilot's canonical routes over HTTP through the real API host (authentication, MVC conventions and filters, the
/// Mediator pipeline with space membership, authorization and validation) on a TestServer over a real, isolated Postgres database with two
/// real spaces and users holding real built-in roles in them. Proves a canonical route never reads, deletes or writes another space's tags,
/// and that the legacy list never reads them.
/// </summary>
[Trait("Category", "E2E")]
public class TargetTagSpaceIsolationE2ETests : IClassFixture<ApiHostE2EFixture<TargetTagSpaceIsolationE2ETests>>
{
    private const int SpaceA = 1;
    private const string CanonicalPath = "/api/v2/target-tags";

    private readonly ApiHostE2EFixture<TargetTagSpaceIsolationE2ETests> _fixture;

    public TargetTagSpaceIsolationE2ETests(ApiHostE2EFixture<TargetTagSpaceIsolationE2ETests> fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task CanonicalList_ShowsOnlyTheRequestSpace()
    {
        var spaceB = await SpaceIsolation.CreateSpaceAsync(_fixture);
        var jwt = await RoutingTestUsers.CreateWithRoleAsync(_fixture, BuiltInRoles.SpaceOwner, SpaceA, spaceB);

        var violations = await SpaceIsolation.ViolationsAsync(_fixture.Client, jwt, new SpaceScopedList(CanonicalPath, CreateTagInSpaceAsync), (SpaceA, spaceB));

        violations.ShouldBeEmpty();
    }

    [Fact]
    public async Task CanonicalList_LeavesOutRowsWithoutASpace_WhichOnlyTheLegacyListStillShows()
    {
        var jwt = await RoutingTestUsers.CreateWithRoleAsync(_fixture, BuiltInRoles.SpaceOwner, SpaceA);
        var spaceless = await CreateTagInSpaceAsync(0);

        var canonical = await SendAsync(jwt, SpaceA, HttpMethod.Get, $"{CanonicalPath}?take=500");
        var legacy = await SendAsync(jwt, SpaceA, HttpMethod.Get, "/api/target-tags/list");

        canonical.Body["data"]!["items"]!.AsArray().Select(n => n!["id"]!.GetValue<int>()).ShouldNotContain(spaceless);
        legacy.Body["data"]!["targetTags"]!.AsArray().Select(n => n!["id"]!.GetValue<int>()).ShouldContain(spaceless, "the legacy list keeps its behaviour");
    }

    [Fact]
    public async Task LegacyList_LeavesOutTheTagsOfAnotherSpace()
    {
        var spaceB = await SpaceIsolation.CreateSpaceAsync(_fixture);
        var jwt = await RoutingTestUsers.CreateWithRoleAsync(_fixture, BuiltInRoles.SpaceOwner, SpaceA);
        var own = await CreateTagInSpaceAsync(SpaceA);
        var foreign = await CreateTagInSpaceAsync(spaceB);

        var response = await SendAsync(jwt, SpaceA, HttpMethod.Get, "/api/target-tags/list");
        var ids = response.Body["data"]!["targetTags"]!.AsArray().Select(n => n!["id"]!.GetValue<int>()).ToList();

        ids.ShouldContain(own);
        ids.ShouldNotContain(foreign, "a caller in space A must not see the tags of space B");
    }

    [Fact]
    public async Task LegacyList_WithoutASpace_IsRefused_ToAnOwnerOfOneSpace()
    {
        var jwt = await RoutingTestUsers.CreateWithRoleAsync(_fixture, BuiltInRoles.SpaceOwner, SpaceA);

        var response = await SendAsync(jwt, null, HttpMethod.Get, "/api/target-tags/list");

        response.Body["code"]!.GetValue<int>().ShouldBe(403, "leaving the space out must not list the tags of every space");
    }

    [Theory]
    [InlineData("GET", "")]
    [InlineData("DELETE", "/1")]
    public async Task CanonicalRoute_WithoutASpace_IsRefused(string method, string pathSuffix)
    {
        var jwt = await RoutingTestUsers.CreateWithRoleAsync(_fixture, BuiltInRoles.SpaceOwner, SpaceA);

        var response = await SendAsync(jwt, null, new HttpMethod(method), CanonicalPath + pathSuffix);

        response.Status.ShouldBe(HttpStatusCode.Forbidden, "a space-scoped permission needs a space; the request must never fall back to all spaces");
    }

    [Fact]
    public async Task CanonicalDelete_OfAnotherSpacesTag_IsNotFound_AndKeepsTheTag()
    {
        var spaceB = await SpaceIsolation.CreateSpaceAsync(_fixture);
        var jwt = await RoutingTestUsers.CreateWithRoleAsync(_fixture, BuiltInRoles.SpaceOwner, SpaceA);
        var foreign = await CreateTagInSpaceAsync(spaceB);

        var response = await SendAsync(jwt, SpaceA, HttpMethod.Delete, $"{CanonicalPath}/{foreign}");

        response.Status.ShouldBe(HttpStatusCode.NotFound);
        response.Body["code"]!.GetValue<int>().ShouldBe(404);
        (await TagExistsAsync(foreign)).ShouldBeTrue("a caller in space A must not delete a tag of space B");
    }

    [Fact]
    public async Task CanonicalDelete_OfAnOwnSpaceTag_DeletesIt()
    {
        var jwt = await RoutingTestUsers.CreateWithRoleAsync(_fixture, BuiltInRoles.SpaceOwner, SpaceA);
        var own = await CreateTagInSpaceAsync(SpaceA);

        var response = await SendAsync(jwt, SpaceA, HttpMethod.Delete, $"{CanonicalPath}/{own}");

        response.Status.ShouldBe(HttpStatusCode.OK);
        (await TagExistsAsync(own)).ShouldBeFalse();
    }

    [Theory]
    [InlineData("POST", "")]
    [InlineData("GET", "?spaceId={0}")]
    public async Task CanonicalRoute_NamingAnotherSpaceInTheRequest_IsForbidden(string method, string query)
    {
        var spaceB = await SpaceIsolation.CreateSpaceAsync(_fixture);
        var jwt = await RoutingTestUsers.CreateWithRoleAsync(_fixture, BuiltInRoles.SpaceOwner, SpaceA);
        var body = method == "POST" ? new { name = $"iso-{Guid.NewGuid():N}", spaceId = spaceB } : null;

        var response = await SendAsync(jwt, SpaceA, new HttpMethod(method), CanonicalPath + string.Format(query, spaceB), body);

        response.Status.ShouldBe(HttpStatusCode.Forbidden, "a space named in the body or query string is authorized like the header's");
    }

    [Theory]
    [InlineData("GET", CanonicalPath, HttpStatusCode.Forbidden, 403)]
    [InlineData("POST", CanonicalPath, HttpStatusCode.Forbidden, 403)]
    [InlineData("GET", "/api/target-tags/list", HttpStatusCode.OK, 500)]
    public async Task ASpaceTheCallerIsNotIn_IsRefused_LikeOneThatDoesNotExist(string method, string path, HttpStatusCode status, int code)
    {
        const int missingSpace = 987654;
        var spaceB = await SpaceIsolation.CreateSpaceAsync(_fixture);
        var jwt = await RoutingTestUsers.CreateWithRoleAsync(_fixture, BuiltInRoles.SpaceOwner, SpaceA);
        var body = method == "POST" ? new { name = $"iso-{Guid.NewGuid():N}" } : null;

        var foreign = await SendAsync(jwt, spaceB, new HttpMethod(method), path, body);
        var missing = await SendAsync(jwt, missingSpace, new HttpMethod(method), path, body);

        foreign.Status.ShouldBe(status);
        foreign.Body["code"]!.GetValue<int>().ShouldBe(code);
        missing.Status.ShouldBe(status);
        missing.Body.ToJsonString().ShouldBe(foreign.Body.ToJsonString().Replace($"SpaceId={spaceB} ", $"SpaceId={missingSpace} "), "the answer must not tell whether the space exists");
    }

    private sealed record ApiResponse(HttpStatusCode Status, JsonNode Body);

    private Task<int> CreateTagInSpaceAsync(int spaceId) => _fixture.Run<ITargetTagDataProvider, int>(async provider =>
    {
        var tag = new TargetTag { Name = $"iso-{Guid.NewGuid():N}", SpaceId = spaceId };

        await provider.AddAsync(tag).ConfigureAwait(false);

        return tag.Id;
    });

    private Task<bool> TagExistsAsync(int id) => _fixture.Run<ITargetTagDataProvider, bool>(async provider => (await provider.GetByIdsAsync([id]).ConfigureAwait(false)).Count == 1);

    private async Task<ApiResponse> SendAsync(string jwt, int? spaceId, HttpMethod method, string path, object body = null)
    {
        using var request = new HttpRequestMessage(method, path);

        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt);

        if (spaceId != null) request.Headers.Add("X-Space-Id", spaceId.ToString());

        if (body != null) request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");

        using var response = await _fixture.Client.SendAsync(request);

        return new ApiResponse(response.StatusCode, JsonNode.Parse(await response.Content.ReadAsStringAsync()));
    }
}
