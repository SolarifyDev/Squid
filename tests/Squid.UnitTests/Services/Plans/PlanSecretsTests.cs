using Squid.Message.Commands.Publishing;
using Squid.Core.Services.Security;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using Squid.Core.Services.Plans;
using Squid.Message.Attributes;
using Squid.Message.Commands.Deployments.Account;
using Squid.Message.Commands.Deployments.Variable;
using Squid.Message.Commands.OctopusImport;
using Squid.Message.Models.Plans;

namespace Squid.UnitTests.Services.Plans;

public class PlanSecretsTests
{
    [Fact]
    public void Find_ReportsEveryMarker_WithItsSourceLabelAndPurpose_ByItsPointer()
    {
        var operation = Operation("""{"variables":[{"name":"a","value":{"$secret":"new","label":"DB password","purpose":"the app's database"},"isSensitive":true},{"name":"b","value":{"$secret":"generate"},"isSensitive":true}]}""", ("id", """{"$secret":"slot-1"}"""));

        var sites = PlanSecrets.Find(operation);

        sites.ShouldBe([new PlanSecretSite("/routeValues/id", "slot-1", null, null), new PlanSecretSite("/body/variables/0/value", "new", "DB password", "the app's database"), new PlanSecretSite("/body/variables/1/value", "generate", null, null)], ignoreOrder: true);
        sites.Count(PlanSecrets.IsInBody).ShouldBe(2);
    }

    [Theory]
    [InlineData("""{"variables":[{"name":"a","value":{"$secret":"new"},"isSensitive":true}]}""", true)]   // [SecretWhen] with its flag set
    [InlineData("""{"variables":[{"name":"a","value":{"$secret":"new"},"isSensitive":false}]}""", false)] // the same field, flag not set
    [InlineData("""{"variables":[{"name":{"$secret":"new"},"isSensitive":true}]}""", false)]              // never a secret field
    [InlineData("""{"name":{"$secret":"new"}}""", false)]
    public void IsSecretField_FollowsTheDeclaredSecretFields(string body, bool expected)
    {
        var operation = Operation(body);

        PlanSecrets.IsSecretField(operation, PlanSecrets.Find(operation).Single(), typeof(UpdateVariableSetCommand)).ShouldBe(expected);
    }

    [Fact]
    public void IsSecretField_AnyFieldInsideASecretField_IsSecret()
    {
        var operation = Operation("""{"credentials":{"password":{"$secret":"new"}},"name":{"$secret":"new"}}""");
        var sites = PlanSecrets.Find(operation);

        PlanSecrets.IsSecretField(operation, sites.Single(s => s.Field == "/body/credentials/password"), typeof(WithSecretBlob)).ShouldBeTrue();
        PlanSecrets.IsSecretField(operation, sites.Single(s => s.Field == "/body/name"), typeof(WithSecretBlob)).ShouldBeFalse();
    }

    // A deployment account's credentials are one secret blob, whatever its account type: any field in them takes a secret.
    [Fact]
    public void IsSecretField_AnAccountsCredentials_TakeASecret_ItsNameDoesNot()
    {
        var operation = Operation("""{"name":{"$secret":"new"},"credentials":{"username":"deploy","password":{"$secret":"new"}}}""");
        var sites = PlanSecrets.Find(operation);

        PlanSecrets.IsSecretField(operation, sites.Single(s => s.Field == "/body/credentials/password"), typeof(CreateDeploymentAccountCommand)).ShouldBeTrue();
        PlanSecrets.IsSecretField(operation, sites.Single(s => s.Field == "/body/name"), typeof(CreateDeploymentAccountCommand)).ShouldBeFalse();
    }

    [Fact]
    public void WithPlaceholders_ReplacesEveryBodyMarker_AndLeavesTheRestAsSent()
    {
        var operation = Operation("""{"variables":[{"name":"a","value":{"$secret":"new"},"isSensitive":true}]}""");

        var bound = Body(PlanSecrets.WithPlaceholders(operation));

        bound["variables"]![0]!["value"]!.GetValue<string>().ShouldBe(PlanSecrets.Placeholder);
        bound["variables"]![0]!["name"]!.GetValue<string>().ShouldBe("a");
        Body(operation)["variables"]![0]!["value"]!["$secret"]!.GetValue<string>().ShouldBe("new", "the operation itself is never changed");
    }

    [Fact]
    public void WithValues_PutsEachValueAtItsPointer_Only()
    {
        var operation = Operation("""{"a":{"$secret":"s1"},"b":{"$secret":"s2"}}""");

        var bound = Body(PlanSecrets.WithValues(operation, new Dictionary<string, string> { ["/body/a"] = "one" }));

        bound["a"]!.GetValue<string>().ShouldBe("one");
        bound["b"]!["$secret"]!.GetValue<string>().ShouldBe("s2");
    }

    [Fact]
    public void WithSlots_ReplacesTheMarkerAtEachPlanPointer_WithItsSlot_InTheRightOperation()
    {
        var operations = new List<PlanOperationDto> { Operation("""{"a":{"$secret":"new","label":"x"}}"""), Operation("""{"a":{"$secret":"new","label":"y"}}""") };

        var sent = PlanSecrets.WithSlots(operations, [("/operations/1/body/a", "slot-y")]);

        Body(sent[0])["a"]!["$secret"]!.GetValue<string>().ShouldBe("new");
        JsonNode.DeepEquals(Body(sent[1])["a"], PlanSecrets.SlotReference("slot-y")).ShouldBeTrue();
    }

    [Fact]
    public void AnOperationWithoutMarkers_IsReturnedAsItIs()
    {
        var operation = Operation("""{"name":"plain"}""");

        PlanSecrets.WithPlaceholders(operation).ShouldBeSameAs(operation);
    }

    [Fact]
    public void TheTarget_IsTheMessageTheFieldAndTheRouteValues_DescribedInTheServersOwnWords()
    {
        var operation = Operation("""{"variables":[{"name":"DbPassword","value":{"$secret":"new","label":"anything the agent says"},"isSensitive":true}]}""", ("Id", "12"));
        var site = PlanSecrets.Find(operation).Single();

        var target = PlanSecrets.TargetOf(operation, site, typeof(UpdateVariableSetCommand));

        (target.Message, target.Field, target.RouteValues).ShouldBe((nameof(UpdateVariableSetCommand), "/variables/0/value", """{"ID":12}"""));
        target.Description.ShouldContain("(Id 12): variables/0/value of 'DbPassword'");
        target.Description.ShouldNotContain("anything the agent says");
    }

    [Fact]
    public void TheTarget_DiffersForAnotherResource_OrAnotherField()
    {
        var first = Operation("""{"variables":[{"name":"a","value":{"$secret":"s"},"isSensitive":true}]}""", ("id", "12"));
        var otherSet = Operation("""{"variables":[{"name":"a","value":{"$secret":"s"},"isSensitive":true}]}""", ("id", "13"));
        var otherField = Operation("""{"variables":[{"name":"b","value":"x","isSensitive":false},{"name":"a","value":{"$secret":"s"},"isSensitive":true}]}""", ("id", "12"));

        var targets = new[] { first, otherSet, otherField }.Select(o => PlanSecrets.TargetOf(o, PlanSecrets.Find(o).Single(s => PlanSecrets.IsInBody(s)), typeof(UpdateVariableSetCommand))).Select(t => (t.Message, t.Field, t.RouteValues)).ToList();

        targets.Distinct().Count().ShouldBe(3);
    }

    // Any change to the operation is another target: a slot filled for one server is never sent to another.
    [Fact]
    public void TheBodyDigest_IgnoresOnlyTheMarkers_AndTheCaseOfNames()
    {
        var asked = Operation("""{"serverUrl":"https://octopus.example","apiKey":{"$secret":"new","label":"Octopus key"}}""");
        var used = Operation("""{"ServerUrl":"https://octopus.example","apiKey":{"$secret":"slot-1"}}""");
        var redirected = Operation("""{"serverUrl":"https://attacker.example","apiKey":{"$secret":"slot-1"}}""");

        PlanSecrets.BodyDigest(used).ShouldBe(PlanSecrets.BodyDigest(asked));
        PlanSecrets.BodyDigest(redirected).ShouldNotBe(PlanSecrets.BodyDigest(asked));
    }

    [Fact]
    public void TheDescription_ShowsWhereTheValueGoes()
    {
        var operation = Operation("""{"serverUrl":"https://octopus.example","apiKey":{"$secret":"new"},"octopusSpaceId":"Spaces-1"}""");

        var target = PlanSecrets.TargetOf(operation, PlanSecrets.Find(operation).Single(), typeof(ProbeOctopusServerCommand));

        target.Description.ShouldContain("apiKey");
        target.Description.ShouldContain("serverUrl https://octopus.example");
    }

    // Names OrdinalIgnoreCase tells apart (the Kelvin sign and k) stay apart: building a target never throws on them.
    [Fact]
    public void TargetOf_NeverThrows_OnNamesThatOnlyLowerCasingWouldMerge()
    {
        var operation = Operation("""{"value":{"$secret":"s"}}""", ("\u212A", "1"), ("k", "2"));

        Should.NotThrow(() => PlanSecrets.TargetOf(operation, PlanSecrets.Find(operation).Single(s => PlanSecrets.IsInBody(s)), typeof(UpdateVariableSetCommand)));
    }

    [Fact]
    public void Scrub_TakesOutEveryValue_AndEveryPartOfItOfFourOrMore()
    {
        var text = "could not parse 'hunter2-long' near 'nter2-lo', nor 'hun'";

        PlanSecrets.Scrub(text, ["hunter2-long"]).ShouldBe("could not parse '***' near '***', nor 'hun'");
        PlanSecrets.Scrub(text, []).ShouldBe(text);
    }

    [Theory]
    [InlineData("""{"variables":[{"name":"a","value":"hunter2","isSensitive":true}]}""", "/body/variables/0/value")]     // a sensitive value written out
    [InlineData("""{"variables":[{"name":"a","value":"***SENSITIVE***","isSensitive":true}]}""", null)]                // the mask a read answers: keep
    [InlineData("""{"variables":[{"name":"a","value":"","isSensitive":true}]}""", null)]
    [InlineData("""{"variables":[{"name":"a","value":"plain","isSensitive":false}]}""", null)]
    [InlineData("""{"variables":[{"name":"a","value":{"$secret":"new"},"isSensitive":true}]}""", null)]
    public void LiteralSecretFields_FindsSecretsWrittenOut_InTypedSecretFields(string body, string expected)
    {
        PlanSecrets.LiteralSecretFields(Operation(body), typeof(UpdateVariableSetCommand)).ShouldBe(expected == null ? [] : [expected]);
    }

    // A flag that is left out has the value the type gives it: an app's variable is a secret unless the request says it is not.
    [Theory]
    [InlineData("""{"variables":[{"name":"A","value":"hunter2"}]}""", true)]
    [InlineData("""{"variables":[{"name":"A","value":"hunter2","isSensitive":true}]}""", true)]
    [InlineData("""{"variables":[{"name":"A","value":"hunter2","isSensitive":false}]}""", false)]
    public void AnAppsVariable_IsASecret_UnlessTheRequestSaysItIsNot(string body, bool secret)
    {
        PlanSecrets.LiteralSecretFields(Operation(body), typeof(PublishPackageCommand)).ShouldBe(secret ? ["/body/variables/0/value"] : []);
        SecretJson.Masked(JsonNode.Parse(body), typeof(PublishPackageCommand)).ToJsonString().Contains("hunter2").ShouldBe(!secret);
    }

    [Theory]
    [InlineData("""{"variables":[{"name":"A","value":{"$secret":"new"}}]}""")]
    [InlineData("""{"variables":[{"name":"A","value":{"$secret":"generate"}}]}""")]
    public void AnAppsVariable_TakesAMarker(string body)
    {
        var operation = Operation(body);

        PlanSecrets.IsSecretField(operation, PlanSecrets.Find(operation).Single(), typeof(PublishPackageCommand)).ShouldBeTrue();
        PlanSecrets.LiteralSecretFields(operation, typeof(PublishPackageCommand)).ShouldBeEmpty();
    }

    // Inside an untyped secret field every text is secret: nothing there says which one is not.
    [Theory]
    [InlineData("""{"name":"azure","credentials":{"clientId":"c","tenantId":"t","key":"azure-key"}}""", "/body/credentials/key")]
    [InlineData("""{"name":"gcp","credentials":{"jsonKey":"service-account-json"}}""", "/body/credentials/jsonKey")]
    [InlineData("""{"name":"aws","credentials":{"roleArn":"arn","externalId":"ext-1"}}""", "/body/credentials/externalId")]
    public void LiteralSecretFields_InsideAnAccountsCredentials_EveryText(string body, string secret)
    {
        PlanSecrets.LiteralSecretFields(Operation(body), typeof(CreateDeploymentAccountCommand)).ShouldContain(secret);
    }

    [Fact]
    public void LiteralSecretFields_APackageStoresSecretsMap_EveryEntry_AndMasksOrMarkersStay()
    {
        var operation = Operation("""{"name":"s3","secrets":{"accessKey":"AKID","secretAccessKey":"s","kept":"********","asked":{"$secret":"new"}}}""");

        PlanSecrets.LiteralSecretFields(operation, typeof(Squid.Message.Commands.PackageStorage.CreatePackageStoreCommand)).ShouldBe(["/body/secrets/accessKey", "/body/secrets/secretAccessKey"]);
    }

    // Outside a secret field a name is only a name: a token URL or a secret's name is an ordinary value.
    [Fact]
    public void LiteralSecretFields_SecretSoundingNamesOutsideASecretField_AreOrdinary()
    {
        var operation = Operation("""{"tokenUrl":"https://login.example/token","secretName":"db","apiKey":"written-out"}""");

        PlanSecrets.LiteralSecretFields(operation, typeof(WithSecretNames)).ShouldBe(["/body/apiKey"]);
    }

    private sealed class WithSecretNames
    {
        public string TokenUrl { get; set; }

        public string SecretName { get; set; }

        [SecretField]
        public string ApiKey { get; set; }
    }

    [Theory]
    [InlineData("""{"variables":[{"value":"x","isSensitive":true,"IsSensitive":false}]}""", "/body/variables/0/IsSensitive")]
    [InlineData("""{"name":"a","NAME":"b"}""", "/body/NAME")]
    [InlineData("""{"name":"a","name":"b"}""", "/body/name")]
    [InlineData("""{"name":"a","variables":[{"name":"x","isSensitive":true}]}""", null)]
    public void PlanBodyNames_FindsAPropertyNamedTwice_AnywhereInTheBody(string body, string expected)
    {
        PlanBodyNames.FirstAmbiguous(Operation(body)).ShouldBe(expected);
    }

    [Fact]
    public void PlanBodyNames_FindsARouteValueNamedTwice()
    {
        PlanBodyNames.FirstAmbiguous(Operation("{}", ("id", "1"), ("Id", "2"))).ShouldBe("/routeValues/Id");
    }

    [Fact]
    public void TheMarkerWords_AreAContract()
    {
        (PlanSecrets.SecretProperty, PlanSecrets.New, PlanSecrets.Generate, PlanSecrets.LabelProperty, PlanSecrets.PurposeProperty).ShouldBe(("$secret", "new", "generate", "label", "purpose"));
    }

    private sealed class WithSecretBlob
    {
        public string Name { get; set; }

        [SecretField]
        public JsonElement? Credentials { get; set; }
    }

    private static PlanOperationDto Operation(string body, params (string Name, string Json)[] routeValues) => new()
    {
        OperationId = "VariableSet_UpdateVariableSet",
        RouteValues = routeValues.ToDictionary(r => r.Name, r => JsonDocument.Parse(r.Json).RootElement.Clone()),
        Body = JsonDocument.Parse(body).RootElement.Clone()
    };

    private static JsonNode Body(PlanOperationDto operation) => JsonNode.Parse(operation.Body!.Value.GetRawText())!;
}
