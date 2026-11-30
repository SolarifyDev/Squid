using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Spaces;
using Squid.E2ETests.Infrastructure;
using Squid.Message.Requests;

namespace Squid.E2ETests.Routing;

/// <summary>A canonical list route of a space-scoped resource, and how to create one item of that resource directly in a given space (returning its id).</summary>
public sealed record SpaceScopedList(string Path, Func<int, Task<int>> CreateInSpace);

/// <summary>
/// The reusable space-isolation check for canonical lists: one item is created in each of two spaces, then the list is read with each
/// space's <c>X-Space-Id</c>. Returns every violation (a space's list showing the other space's item, or missing its own), so a test asserts
/// the result is empty. The caller must be allowed to read the list in both spaces.
/// </summary>
public static class SpaceIsolation
{
    public static async Task<List<string>> ViolationsAsync(HttpClient client, string jwt, SpaceScopedList list, (int A, int B) spaces)
    {
        var itemInA = await list.CreateInSpace(spaces.A).ConfigureAwait(false);
        var itemInB = await list.CreateInSpace(spaces.B).ConfigureAwait(false);

        var violations = await ViolationsInSpaceAsync(client, jwt, list.Path, (spaces.A, itemInA, itemInB)).ConfigureAwait(false);

        violations.AddRange(await ViolationsInSpaceAsync(client, jwt, list.Path, (spaces.B, itemInB, itemInA)).ConfigureAwait(false));

        return violations;
    }

    public static async Task<int> CreateSpaceAsync<TTestClass>(ApiHostE2EFixture<TTestClass> fixture)
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var space = new Space { Name = $"iso-{suffix}", Slug = $"iso-{suffix}" };

        await fixture.Run<ISpaceDataProvider>(provider => provider.AddAsync(space)).ConfigureAwait(false);

        return space.Id;
    }

    private static async Task<List<string>> ViolationsInSpaceAsync(HttpClient client, string jwt, string path, (int SpaceId, int Own, int Foreign) expectation)
    {
        var ids = await ListIdsAsync(client, jwt, path, expectation.SpaceId).ConfigureAwait(false);
        var violations = new List<string>();

        if (ids.Contains(expectation.Foreign)) violations.Add($"GET {path} in space {expectation.SpaceId} shows item {expectation.Foreign} of another space");

        if (!ids.Contains(expectation.Own)) violations.Add($"GET {path} in space {expectation.SpaceId} does not show its own item {expectation.Own}");

        return violations;
    }

    private static async Task<List<int>> ListIdsAsync(HttpClient client, string jwt, string path, int spaceId)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{path}?take={PagedRequest.MaxTake}");

        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
        request.Headers.Add("X-Space-Id", spaceId.ToString());

        using var response = await client.SendAsync(request).ConfigureAwait(false);
        var body = JsonNode.Parse(await response.Content.ReadAsStringAsync().ConfigureAwait(false));

        return body!["data"]?["items"]?.AsArray().Select(n => n!["id"]!.GetValue<int>()).ToList() ?? throw new InvalidOperationException($"GET {path} in space {spaceId} answered HTTP {(int)response.StatusCode} without a page: {body}");
    }
}
