using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using Squid.Core.Services.Plans;
using Squid.Message.Models.Plans;

namespace Squid.UnitTests.Services.Plans;

public class PlanReferencesTests
{
    [Fact]
    public void Find_ReportsEveryReference_ByItsPointerInTheOperation()
    {
        var operation = Operation("""{"name":"x","scopes":[{"value":{"$ref":"dev","path":"/environment/id"}}]}""", ("id", """{"$ref":"proj","path":"/id"}"""));

        var sites = PlanReferences.Find(operation);

        sites.ShouldBe([new PlanReferenceSite("/routeValues/id", "proj", "/id"), new PlanReferenceSite("/body/scopes/0/value", "dev", "/environment/id")], ignoreOrder: true);
    }

    [Theory]
    [InlineData("proj", "/id", true)]
    [InlineData("proj", "", true)]           // the whole result
    [InlineData("later", "/id", false)]      // not (yet) an earlier operation: forward or unknown
    [InlineData("proj", null, false)]        // no path
    [InlineData("proj", "id", false)]        // not a JSON pointer
    public void Validate_AcceptsOnlyAPointerIntoAnEarlierResult(string reference, string path, bool valid)
    {
        var target = path == null ? $$"""{"$ref":"{{reference}}"}""" : $$"""{"$ref":"{{reference}}","path":"{{path}}"}""";

        var issues = PlanReferences.Validate(Operation($$"""{"projectId":{{target}}}"""), ["proj"]);

        issues.Count.ShouldBe(valid ? 0 : 1);
        if (!valid) issues[0].Code.ShouldBe(PlanIssueCodes.InvalidReference);
    }

    [Fact]
    public void Placeholders_FollowTheTargetFieldType_AndRecordEachSiteInTheMessage()
    {
        var sites = new List<PlanReferenceSite>();
        var body = JsonNode.Parse("""{"id":{"$ref":"a","path":"/id"},"name":{"$ref":"a","path":"/name"},"enabled":{"$ref":"a","path":"/on"},"tags":[{"$ref":"a","path":"/t"}],"child":{"count":{"$ref":"a","path":"/n"}},"other":{"$ref":"a","path":"/o"}}""");

        var bound = PlanReferences.WithPlaceholders(body, typeof(Target), string.Empty, sites);

        bound.ToJsonString().ShouldBe("""{"id":0,"name":"","enabled":false,"tags":[""],"child":{"count":0},"other":null}""");
        sites.Select(s => s.Field).ShouldBe(["/id", "/name", "/enabled", "/tags/0", "/child/count", "/other"]);
        bound.Deserialize<Target>(new JsonSerializerOptions(JsonSerializerDefaults.Web)).ShouldNotBeNull();
    }

    [Theory]
    [InlineData(typeof(int), "0")]
    [InlineData(typeof(int?), "0")]
    [InlineData(typeof(string), "")]
    public void RoutePlaceholder_IsTheTextOfTheTypedPlaceholder(Type type, string expected)
    {
        PlanReferences.RoutePlaceholder(type).ShouldBe(expected);
    }

    [Theory]
    [InlineData("Child.Count", true)]
    [InlineData("Scopes[0].Value", true)]
    [InlineData("Scopes[0].Value.Inner", true)]
    [InlineData("Scopes[1].Value", false)]
    [InlineData("Name", false)]
    public void IsAbout_MatchesAValidationFailureOnAReferencedField(string propertyName, bool about)
    {
        PlanReferences.IsAbout([new PlanReferenceSite("/child/count", "a", "/n"), new PlanReferenceSite("/scopes/0/value", "a", "/v")], propertyName).ShouldBe(about);
    }

    [Fact]
    public void Resolve_ReplacesEveryReferenceByWhatItsPointerFindsInTheEarlierResult_TextFieldsTakingTheLiteralText()
    {
        var results = new Dictionary<string, JsonNode> { ["a"] = JsonNode.Parse("""{"id":42,"name":"orders","list":[{"v":7}],"on":true}""") };
        var operation = Operation("""{"id":{"$ref":"a","path":"/id"},"name":{"$ref":"a","path":"/id"},"tags":[{"$ref":"a","path":"/list/0/v"},"kept"],"child":{"count":{"$ref":"a","path":"/list/0/v"}},"enabled":{"$ref":"a","path":"/on"}}""", ("id", """{"$ref":"a","path":"/id"}"""), ("name", "\"literal\""));

        var resolved = PlanReferences.Resolve(operation, typeof(Target), results);

        resolved.Body!.Value.GetRawText().ShouldBe("""{"id":42,"name":"42","tags":["7","kept"],"child":{"count":7},"enabled":true}""");
        resolved.RouteValues["id"].GetRawText().ShouldBe("42");
        resolved.RouteValues["name"].GetString().ShouldBe("literal");
        PlanReferences.Find(resolved).ShouldBeEmpty("nothing is left to resolve");
        (resolved.Ref, resolved.OperationId).ShouldBe(("op", "X"));
    }

    [Theory]
    [InlineData("missing", "/id")]       // the operation it names has no result
    [InlineData("a", "/nope")]           // nothing at the path
    [InlineData("a", "/list/5")]         // past the end of an array
    [InlineData("a", "/name/x")]         // into a scalar
    public void Resolve_RefusesAReferenceThatFindsNothing(string reference, string path)
    {
        var results = new Dictionary<string, JsonNode> { ["a"] = JsonNode.Parse("""{"id":42,"name":"orders","list":[{"v":7}]}""") };
        var operation = Operation($$$"""{"id":{"$ref":"{{{reference}}}","path":"{{{path}}}"}}""");

        var resolve = () => PlanReferences.Resolve(operation, typeof(Target), results);

        resolve.ShouldThrow<Squid.Core.Services.Plans.Exceptions.PlanOperationRejectedException>().Issues.ShouldHaveSingleItem().Code.ShouldBe(PlanIssueCodes.InvalidReference);
    }

    [Theory]
    [InlineData("", """{"a/b":{"~x":[1,2]}}""")]
    [InlineData("/a~1b", """{"~x":[1,2]}""")]
    [InlineData("/a~1b/~0x/1", "2")]
    public void TryFind_FollowsRfc6901Pointers(string pointer, string expected)
    {
        PlanReferences.TryFind(JsonNode.Parse("""{"a/b":{"~x":[1,2]}}"""), pointer, out var found).ShouldBeTrue();

        found!.ToJsonString().ShouldBe(expected);
    }

    private static PlanOperationDto Operation(string body, params (string Name, string Value)[] routeValues) => new() { Ref = "op", OperationId = "X", Body = JsonDocument.Parse(body).RootElement, RouteValues = routeValues.ToDictionary(r => r.Name, r => JsonDocument.Parse(r.Value).RootElement) };

    public sealed class Target
    {
        public int Id { get; set; }

        public string Name { get; set; }

        public bool Enabled { get; set; }

        public List<string> Tags { get; set; }

        public Child Child { get; set; }

        public object Other { get; set; }
    }

    public sealed class Child
    {
        public int? Count { get; set; }
    }
}
