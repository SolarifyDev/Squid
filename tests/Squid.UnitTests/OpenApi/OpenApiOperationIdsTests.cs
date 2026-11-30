using System.Linq;
using Squid.Api.OpenApi;
using Squid.Api.Routing;

namespace Squid.UnitTests.OpenApi;

public class OpenApiOperationIdsTests
{
    [Theory]
    [InlineData(new[] { "GET api/widgets/list" }, "GET api/widgets/list", "Widgets_List_Legacy")]
    [InlineData(new[] { "GET api/widgets/list", "POST api/widgets/list" }, "GET api/widgets/list", "Widgets_List_Legacy1")]
    [InlineData(new[] { "POST api/widgets/list", "GET api/widgets/list" }, "POST api/widgets/list", "Widgets_List_Legacy2")]
    [InlineData(new[] { "GET api/widgets/all", "GET api/widgets/list", "GET api/widgets" }, "GET api/widgets/list", "Widgets_List_Legacy3")]
    public void Legacy_IsNumberedOnlyAmongSeveralRoutes_ByTheirOrdinalOrder(string[] actionRoutes, string route, string expected)
    {
        OpenApiOperationIds.Legacy("Widgets", "List", route, actionRoutes).ShouldBe(expected);
    }

    [Fact]
    public void Legacy_DoesNotDependOnTheOrderTheRoutesWereDiscoveredIn()
    {
        string[] routes = ["GET api/widgets/list", "POST api/widgets/query", "GET api/widgets"];

        var forward = routes.Select(r => OpenApiOperationIds.Legacy("Widgets", "List", r, routes)).ToList();
        var backward = routes.Select(r => OpenApiOperationIds.Legacy("Widgets", "List", r, routes.Reverse().ToArray())).ToList();

        forward.ShouldBe(backward);
        forward.ShouldBeUnique();
    }

    [Fact]
    public void Of_ACanonicalRoute_IsItsRoutesId_AndTheLegacyRouteOfTheSameActionNeverCollidesWithIt()
    {
        var canonical = FakeApiDescriptions.Of("GET", "api/v2/widgets", metadata: new CanonicalRouteMetadata("Widgets_List"));
        var legacy = FakeApiDescriptions.Of("GET", "api/widgets/list");
        var all = new[] { canonical, legacy };

        OpenApiOperationIds.Of(canonical, all).ShouldBe("Widgets_List");
        OpenApiOperationIds.Of(legacy, all).ShouldBe("Widgets_List_Legacy");
    }

    [Fact]
    public void Of_CountsOnlyTheLegacyRoutesOfTheSameAction()
    {
        var first = FakeApiDescriptions.Of("GET", "api/widgets/list");
        var second = FakeApiDescriptions.Of("POST", "api/widgets/list");
        var otherAction = FakeApiDescriptions.Of("POST", "api/widgets/create", action: "Create");
        var all = new[] { first, second, otherAction };

        all.Select(d => OpenApiOperationIds.Of(d, all)).ShouldBe(["Widgets_List_Legacy1", "Widgets_List_Legacy2", "Widgets_Create_Legacy"]);
    }
}
