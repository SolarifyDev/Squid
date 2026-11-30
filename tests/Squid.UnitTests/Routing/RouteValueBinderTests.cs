using Squid.Api.Routing;
using Squid.Message.Attributes;

namespace Squid.UnitTests.Routing;

public class RouteValueBinderTests
{
    [Fact]
    public void RouteValue_ReplacesTheSameNamedPropertyGivenByTheBody()
    {
        var command = new Sample { Id = 5, Name = "kept" };

        RouteValueBinder.Merge(command, new Dictionary<string, string> { ["id"] = "7" });

        command.Id.ShouldBe(7);
        command.Name.ShouldBe("kept");
    }

    [Fact]
    public void RouteValue_ReplacesTheWholeCollectionOfTheAliasedProperty()
    {
        var command = new BulkSample { Ids = [5, 6] };

        RouteValueBinder.Merge(command, new Dictionary<string, string> { ["id"] = "7" });

        command.Ids.ShouldBe([7]);
    }

    [Theory]
    [InlineData(typeof(Sample), "id", "Id")]
    [InlineData(typeof(Sample), "TAGS", "Tags")]
    [InlineData(typeof(Sample), "unknown", null)]
    [InlineData(typeof(BulkSample), "id", "Ids")]
    [InlineData(typeof(BulkSample), "ids", null)]
    [InlineData(typeof(BulkSampleWithId), "id", "Ids")]
    [InlineData(typeof(string), "length", null)]
    public void FindProperty_MatchesByAliasFirstThenByNameIgnoringCase(Type type, string routeValue, string expectedProperty)
    {
        (RouteValueBinder.FindProperty(type, routeValue)?.Name).ShouldBe(expectedProperty);
    }

    [Fact]
    public void RouteValue_FillsArrayAndNullableProperties()
    {
        var command = new Sample();

        RouteValueBinder.Merge(command, new Dictionary<string, string> { ["tags"] = "web", ["optional"] = "3" });

        command.Tags.ShouldBe(["web"]);
        command.Optional.ShouldBe(3);
    }

    [Theory]
    [InlineData(typeof(string), false)]
    [InlineData(typeof(int), false)]
    [InlineData(typeof(CancellationToken), false)]
    [InlineData(typeof(Sample), true)]
    public void IsMessage_IsTrueOnlyForClassesOtherThanString(Type type, bool expected)
    {
        RouteValueBinder.IsMessage(type).ShouldBe(expected);
    }

    public class Sample
    {
        public int Id { get; set; }

        public string Name { get; set; }

        public string[] Tags { get; set; }

        public int? Optional { get; set; }
    }

    public class BulkSample
    {
        [FromRouteValue("id")]
        public List<int> Ids { get; set; }
    }

    public class BulkSampleWithId
    {
        public int Id { get; set; }

        [FromRouteValue("id")]
        public List<int> Ids { get; set; }
    }
}
