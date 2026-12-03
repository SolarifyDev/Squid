using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using Squid.Core.Services.Plans;
using Squid.Core.Settings.Authentication;
using Squid.Message.Enums;
using Squid.Message.Models.Plans;

namespace Squid.UnitTests.Services.Plans;

/// <summary>What a plan token hashes: the canonical JSON of the request as sent (<see cref="PlanRequestHash"/>) and the stamps of the resources it names (<see cref="StateFingerprint"/>).</summary>
public class PlanHashingTests
{
    private readonly PlanRequestHash _hash = new(new JwtSymmetricKeySetting(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string> { ["Authentication:Jwt:SymmetricKey"] = "unit-test-jwt-key" }).Build()));

    [Fact]
    public void CanonicalJson_SortsKeys_DropsWhitespace_AndKeepsNumbersAsWritten()
    {
        var text = CanonicalJson.Of(JsonNode.Parse("""{ "b": [ 1.50, {"z": true, "a": null} ], "a": "é\"x", "c": 1e3 }"""));

        text.ShouldBe("""{"a":"é\"x","b":[1.50,{"a":null,"z":true}],"c":1e3}""");
    }

    [Fact]
    public void RequestHash_IgnoresKeyOrderAndWhitespace()
    {
        var first = _hash.Of(1, [Operation("""{"name":"Dev","sortOrder":1}""")]);
        var second = _hash.Of(1, [Operation("""{ "sortOrder" : 1, "name" : "Dev" }""")]);

        first.ShouldBe(second);
        first.ShouldMatch("^[0-9a-f]{64}$");
    }

    [Fact]
    public void RequestHash_IsPinned()
    {
        _hash.Of(1, [Operation("""{"name":"Dev"}""")]).ShouldBe("bc796c9b0fdc5e5f9d754a33c07ee1aff1b5958a2c118dcb9dd5b984b043ff14", customMessage: "re-pin only for a deliberate change of the hashed document");
    }

    [Theory]
    [InlineData(2, "Dev", "env", "id", "5")]          // another space
    [InlineData(1, "Prod", "env", "id", "5")]         // another body value (a secret changes it the same way)
    [InlineData(1, "Dev", "other", "id", "5")]        // another ref
    [InlineData(1, "Dev", "env", "id", "6")]          // another route value
    public void RequestHash_ChangesWithAnythingSent(int space, string name, string reference, string routeName, string routeValue)
    {
        var baseline = _hash.Of(1, [Operation($$"""{"name":"Dev"}""", "env", ("id", "5"))]);

        _hash.Of(space, [Operation($$"""{"name":"{{name}}"}""", reference, (routeName, routeValue))]).ShouldNotBe(baseline);
    }

    [Fact]
    public void RequestHash_HashesAReferenceLiterally()
    {
        var reference = _hash.Of(1, [Operation("""{"projectId":{"$ref":"proj","path":"/id"}}""")]);
        var other = _hash.Of(1, [Operation("""{"projectId":{"$ref":"proj","path":"/project/id"}}""")]);

        reference.ShouldNotBe(other);
    }

    [Fact]
    public void RequestHash_TreatsAMissingBodyOrRouteMap_AsEmpty()
    {
        _hash.Of(1, [new PlanOperationDto { Ref = "a", OperationId = "X" }]).ShouldBe(_hash.Of(1, [new PlanOperationDto { Ref = "a", OperationId = "X", Body = JsonDocument.Parse("{}").RootElement, RouteValues = [] }]));
    }

    [Fact]
    public void StateFingerprint_IgnoresOrderAndDuplicates_ButNotAStampChange()
    {
        var first = StateFingerprint.Of([new(ResourceKind.Environment, 2, "t1"), new(ResourceKind.Project, 1, "v3"), new(ResourceKind.Environment, 2, "t1")]);
        var reordered = StateFingerprint.Of([new(ResourceKind.Project, 1, "v3"), new(ResourceKind.Environment, 2, "t1")]);
        var changed = StateFingerprint.Of([new(ResourceKind.Project, 1, "v4"), new(ResourceKind.Environment, 2, "t1")]);
        var appeared = StateFingerprint.Of([new(ResourceKind.Project, 1, "v3"), new(ResourceKind.Environment, 2, "absent")]);

        first.ShouldBe(reordered);
        changed.ShouldNotBe(first);
        appeared.ShouldNotBe(first);
    }

    [Fact]
    public void StateFingerprint_IsPinned()
    {
        StateFingerprint.Of([new(ResourceKind.Environment, 2, "2026-12-03T00:00:00.000000Z")]).ShouldBe("b123d175bf2a672fa4dfaecbf9e6564d52b810ac18c3cc08d5e7a78511450c0d");
    }

    private static PlanOperationDto Operation(string body, string reference = "env", params (string Name, string Value)[] routeValues) => new()
    {
        Ref = reference,
        OperationId = "Environment_UpdateEnvironment",
        Body = JsonDocument.Parse(body).RootElement,
        RouteValues = routeValues.ToDictionary(r => r.Name, r => JsonDocument.Parse(r.Value).RootElement)
    };
}
