using Microsoft.AspNetCore.Routing;
using Squid.Api.Routing;

namespace Squid.UnitTests.Routing;

public class LegacyRouteHeadersTests
{
    private static readonly DateTimeOffset DeprecatedSince = new(2026, 11, 29, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Deprecation_IsTheStructuredFieldDateOfTheDeprecation()
    {
        LegacyRouteHeaders.DeprecationValue(Metadata("api/target-tags")).ShouldBe("@1795910400");
    }

    [Theory]
    [InlineData("api/target-tags", "", "/api/target-tags")]
    [InlineData("api/target-tags/{id:int}", "", "/api/target-tags")]
    [InlineData("api/target-tags/{id:int}", "id=7", "/api/target-tags/7")]
    [InlineData("api/projects/{projectId:int}/channels/{id:int}", "projectId=3", "/api/projects/3/channels")]
    [InlineData("api/projects/{projectId:int}/channels/{id:int}", "id=9", "/api/projects")]
    [InlineData("api/files/{name}", "name=a b/c", "/api/files/a%20b%2Fc")]
    [InlineData("api/releases/v{version}", "", "/api/releases")]
    public void SuccessorPath_FillsKnownRouteValuesAndStopsAtTheFirstUnknown(string template, string routeValues, string expected)
    {
        LegacyRouteHeaders.SuccessorPath(template, Values(routeValues)).ShouldBe(expected);
    }

    [Fact]
    public void Link_NamesTheSuccessorVersionUnderThePathBase()
    {
        LegacyRouteHeaders.LinkValue(Metadata("api/target-tags/{id:int}"), "/squid", Values("id=4")).ShouldBe("</squid/api/target-tags/4>; rel=\"successor-version\"");
    }

    private static LegacyRouteMetadata Metadata(string successorTemplate) => new("Op_Legacy", "GET", successorTemplate, DeprecatedSince);

    private static RouteValueDictionary Values(string pairs)
    {
        var values = new RouteValueDictionary();

        foreach (var pair in pairs.Split(',', StringSplitOptions.RemoveEmptyEntries)) values[pair.Split('=')[0]] = pair.Split('=')[1];

        return values;
    }
}
