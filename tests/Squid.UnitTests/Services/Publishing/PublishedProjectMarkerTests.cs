using System.Linq;
using Squid.Core.Services.Publishing;
using Squid.Message.Models.Publishing;

namespace Squid.UnitTests.Services.Publishing;

public class PublishedProjectMarkerTests
{
    [Fact]
    public void RoundTrips()
    {
        var marker = new PublishedProjectMarker("Acme.Web", "static-site", "abc123");

        PublishedProjectMarker.TryParse(marker.ToJson()).ShouldBe(marker);
        marker.ToJson().ShouldBe("""{"squidPublish":{"packageId":"Acme.Web","recipe":"static-site","planHash":"abc123"}}""", "what is not known is not written");

        var full = marker with { StepsHash = "def456", KeepsSteps = true };

        PublishedProjectMarker.TryParse(full.ToJson()).ShouldBe(full);
    }

    // An app that never had parts keeps the marker every Squid before wrote; one that had some says so for good.
    [Fact]
    public void Parts_AreWritten_OnlyByAnAppThatHadSome()
    {
        var marker = new PublishedProjectMarker("p", "r", "h");
        AppPart[] parts = [new() { Name = "api", Dockerfile = "Dockerfile", Port = 8080, Public = true }, new() { Name = "worker", Command = "work --all" }];

        marker.ToJson().ShouldBe("""{"squidPublish":{"packageId":"p","recipe":"r","planHash":"h"}}""");
        (marker with { Parts = parts }).ToJson().ShouldBe("""{"squidPublish":{"packageId":"p","recipe":"r","planHash":"h","parts":[{"name":"api","dockerfile":"Dockerfile","port":8080,"public":true},{"name":"worker","command":"work --all"}]}}""");

        PublishedProjectMarker.TryParse(marker.ToJson()).Parts.ShouldBeNull();
        PublishedProjectMarker.TryParse((marker with { Parts = [] }).ToJson()).Parts.ShouldBeEmpty();
        PublishedProjectMarker.TryParse((marker with { Parts = parts }).ToJson()).Parts.ShouldBe(parts);
    }

    // An older server writes its marker anew without what it does not know, and keeps the rest: so the project still says that there was a Dockerfile.
    [Fact]
    public void ADockerfile_IsRemembered_AlsoAfterAnOlderServerWroteTheMarker()
    {
        var marker = new PublishedProjectMarker("p", "r", "h");
        var given = (marker with { DockerfileSha256 = "ab12" }).ToJson("""{"description":"Shop"}""");

        given.ShouldBe("""{"description":"Shop","squidPublish":{"packageId":"p","recipe":"r","planHash":"h"},"squidPublishDockerfile":"ab12"}""");
        PublishedProjectMarker.TryParse(given).DockerfileSha256.ShouldBe("ab12");

        var older = (PublishedProjectMarker.TryParse(given) with { DockerfileSha256 = null }).ToJson(given);
        PublishedProjectMarker.TryParse(older).DockerfileSha256.ShouldBe("ab12");

        PublishedProjectMarker.TryParse((marker with { DockerfileSha256 = "" }).ToJson(older)).DockerfileSha256.ShouldBe("");
        PublishedProjectMarker.TryParse(marker.ToJson()).DockerfileSha256.ShouldBeNull();
    }

    [Fact]
    public void ADockerfile_IsNeitherCopiedToAnotherProject_NorForgottenByAnEdit()
    {
        var app = (new PublishedProjectMarker("p", "r", "h") { DockerfileSha256 = "ab12" }).ToJson();

        PublishedProjectMarker.Keep(app, storedJson: null).ShouldBe("{}");
        PublishedProjectMarker.TryParse(PublishedProjectMarker.Keep("""{"description":"new"}""", app)).DockerfileSha256.ShouldBe("ab12");
        PublishedProjectMarker.TryParse(PublishedProjectMarker.Keep(app.Replace("ab12", "cd34", StringComparison.Ordinal), app)).DockerfileSha256.ShouldBe("ab12");
        PublishedProjectMarker.Keep(app, app).ShouldBeSameAs(app);
    }

    [Fact]
    public void WhatTheAppIsBuiltWith_IsRemembered_AndOnlyPublishingWritesIt()
    {
        var marker = new PublishedProjectMarker("p", "r", "h");
        var app = (marker with { Runtime = "node 24" }).ToJson("""{"description":"Shop"}""");

        app.ShouldBe("""{"description":"Shop","squidPublish":{"packageId":"p","recipe":"r","planHash":"h"},"squidPublishRuntime":"node 24"}""");
        PublishedProjectMarker.TryParse(marker.ToJson(app)).Runtime.ShouldBe("node 24", "an older server knows nothing of it and must not lose it");
        PublishedProjectMarker.TryParse(marker.ToJson()).Runtime.ShouldBeNull();

        PublishedProjectMarker.Keep(app, storedJson: null).ShouldBe("""{"description":"Shop"}""");
        PublishedProjectMarker.TryParse(PublishedProjectMarker.Keep(app.Replace("24", "22", StringComparison.Ordinal), app)).Runtime.ShouldBe("node 24");
        PublishedProjectMarker.Keep(app, app).ShouldBeSameAs(app);
    }

    // The Json of an app, sent to make another project or to change one: neither gets its parts that way.
    [Fact]
    public void Parts_AreNeitherCopiedToAnotherProject_NorChangedByAnEdit()
    {
        var app = (new PublishedProjectMarker("p", "r", "h") { Parts = [new AppPart { Name = "api", Public = true }, new AppPart { Name = "worker" }] }).ToJson();
        var edited = app.Replace("worker", "evil", StringComparison.Ordinal);

        PublishedProjectMarker.Keep(app, storedJson: null).ShouldBe("{}");
        PublishedProjectMarker.TryParse(PublishedProjectMarker.Keep(edited, app)).Parts.Select(p => p.Name).ShouldBe(["api", "worker"]);
    }

    [Theory]
    [InlineData("{\"description\":\"Shop\",\"nested\":{\"a\":1}}")]
    [InlineData("{\"SourceId\":\"Projects-1\"}")]
    public void ToJson_KeepsEverythingElseInTheObject(string existing)
    {
        var merged = new PublishedProjectMarker("p", "r", "h").ToJson(existing);

        var before = System.Text.Json.Nodes.JsonNode.Parse(existing).AsObject();
        var after = System.Text.Json.Nodes.JsonNode.Parse(merged).AsObject();

        foreach (var pair in before) after[pair.Key]!.ToJsonString().ShouldBe(pair.Value!.ToJsonString());

        PublishedProjectMarker.TryParse(merged).ShouldBe(new PublishedProjectMarker("p", "r", "h"));
    }

    [Fact]
    public void ToJson_ReplacesTheOldMarker_NotAddsASecond()
    {
        var first = new PublishedProjectMarker("p", "r", "old").ToJson("{\"description\":\"Shop\"}");
        var second = new PublishedProjectMarker("p", "r", "new").ToJson(first);

        PublishedProjectMarker.TryParse(second).PlanHash.ShouldBe("new");
        System.Text.RegularExpressions.Regex.Matches(second, "squidPublish").Count.ShouldBe(1);
        second.ShouldContain("\"description\":\"Shop\"");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("[1,2]")]
    public void ToJson_WithNothingUsableToKeep_IsJustTheMarker(string existing)
    {
        PublishedProjectMarker.TryParse(new PublishedProjectMarker("p", "r", "h").ToJson(existing)).ShouldNotBeNull();
    }

    private const string Marker = "\"squidPublish\":{\"packageId\":\"p\",\"recipe\":\"r\",\"planHash\":\"h\"}";
    private const string Older = "\"squidPublish\":{\"packageId\":\"p\",\"recipe\":\"r\",\"planHash\":\"old\"}";

    [Theory]
    // Nothing of publishing's on either side, or the right marker already: byte for byte what was sent, whatever it is.
    [InlineData(null, null, null)]
    [InlineData("", "", "")]
    [InlineData("not json", null, "not json")]
    [InlineData("[1, 2]", "{}", "[1, 2]")]
    [InlineData("{ \"description\" : \"Ürün 商店\" }", "{\"description\":\"x\"}", "{ \"description\" : \"Ürün 商店\" }")]
    [InlineData("{ \"description\": \"new\", " + Marker + " }", "{" + Marker + "}", "{ \"description\": \"new\", " + Marker + " }")]
    // Added, changed or sent twice.
    [InlineData("{\"SourceId\":\"Projects-1\"," + Marker + "}", "{\"SourceId\":\"Projects-1\"}", "{\"SourceId\":\"Projects-1\"}")]
    [InlineData("{" + Marker + "}", null, "{}")]
    [InlineData("{" + Marker + "}", "not json", "{}")]
    [InlineData("{" + Older + ",\"a\":1.0}", "{" + Marker + "}", "{\"a\":1.0," + Marker + "}")]
    [InlineData("{\"squidPublish\":null}", "{" + Marker + "}", "{" + Marker + "}")]
    [InlineData("{" + Marker + "," + Older + "}", "{" + Marker + "}", "{" + Marker + "}")]
    [InlineData("{\"\\u0073quidPublish\":{\"packageId\":\"q\"}}", null, "{}")]
    // Removed, or no Json to put it in.
    [InlineData("{\"d\\\"é\":{ \"b\" : [1, 2] },\"n\":\"\\u5546\"}", "{" + Marker + "}", "{\"d\\\"é\":{ \"b\" : [1, 2] },\"n\":\"\\u5546\"," + Marker + "}")]
    [InlineData("{}", "{\"description\":\"old\"," + Marker + "}", "{" + Marker + "}")]
    [InlineData("", "{" + Marker + "}", "{" + Marker + "}")]
    [InlineData(null, "{" + Marker + "}", null)]
    [InlineData("not json", "{" + Marker + "}", "{" + Marker + "}")]
    // Only the object's own key is publishing's.
    [InlineData("{\"nested\":{" + Marker + "},\"SquidPublish\":1}", "{}", "{\"nested\":{" + Marker + "},\"SquidPublish\":1}")]
    public void Keep_LeavesTheMarkerAsItIsStored_AndTheRestAsSent(string sent, string stored, string kept)
    {
        PublishedProjectMarker.Keep(sent, stored).ShouldBe(kept);
    }

    [Fact]
    public void JsonKey_IsPinned_BecauseItIsStoredInEveryPublishedProject()
    {
        PublishedProjectMarker.JsonKey.ShouldBe("squidPublish");
        new PublishedProjectMarker("p", "r", "h").ToJson().ShouldBe("{\"squidPublish\":{\"packageId\":\"p\",\"recipe\":\"r\",\"planHash\":\"h\"}}");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("{\"SourceId\":\"Projects-1\",\"Description\":\"imported\"}")]
    [InlineData("{\"squidPublish\":\"text\"}")]
    [InlineData("{\"squidPublish\":{\"recipe\":\"r\"}}")]
    public void AnythingElse_HasNoMarker(string json)
    {
        PublishedProjectMarker.TryParse(json).ShouldBeNull();
    }

    private static DeploymentPlan Plan(string script, params string[] roles)
    {
        var action = new PlanAction { Name = "Run", ActionType = "Squid.Script", Properties = { ["a"] = "1", ["b"] = script } };

        return new DeploymentPlan { Steps = [new PlanStep { Name = "Run", TargetRoles = roles.ToList(), Actions = [action] }] };
    }

    [Fact]
    public void Fingerprint_IsStable_AndIgnoresTheOrderOfRoles()
    {
        DeploymentPlanFingerprint.Of(Plan("x", "web", "edge")).ShouldBe(DeploymentPlanFingerprint.Of(Plan("x", "edge", "web")));
    }

    [Fact]
    public void Fingerprint_IgnoresThePropertyOrder()
    {
        var one = Plan("x");
        var other = Plan("x");

        other.Steps[0].Actions[0].Properties = new Dictionary<string, string> { ["b"] = "x", ["a"] = "1" };

        DeploymentPlanFingerprint.Of(one).ShouldBe(DeploymentPlanFingerprint.Of(other));
    }

    [Fact]
    public void Fingerprint_ChangesWhenAnythingThatEndsUpInTheProcessChanges()
    {
        var baseline = DeploymentPlanFingerprint.Of(Plan("x", "web"));

        DeploymentPlanFingerprint.Of(Plan("y", "web")).ShouldNotBe(baseline);
        DeploymentPlanFingerprint.Of(Plan("x", "web", "edge")).ShouldNotBe(baseline);

        var renamed = Plan("x", "web");
        renamed.Steps[0].Name = "Other";

        DeploymentPlanFingerprint.Of(renamed).ShouldNotBe(baseline);

        var packaged = Plan("x", "web");
        packaged.Steps[0].Actions[0].Package = new PlanPackageReference { PackageId = "p" };

        DeploymentPlanFingerprint.Of(packaged).ShouldNotBe(baseline);
    }
}
