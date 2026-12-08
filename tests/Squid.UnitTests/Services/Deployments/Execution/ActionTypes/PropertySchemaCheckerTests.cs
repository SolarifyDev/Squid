using System.Linq;
using System.Text.Json;
using Squid.Core.Services.DeploymentExecution.Handlers;
using Squid.Message.Models.Deployments.ActionTypes;
using static Squid.Core.Services.DeploymentExecution.Handlers.PropertySchemas;

namespace Squid.UnitTests.Services.Deployments.Execution.ActionTypes;

/// <summary>The schema subset one keyword at a time: what each reports, at which JSON pointer, and that a value is never quoted.</summary>
public class PropertySchemaCheckerTests
{
    private static readonly PropertySchema Item = Obj(("Name", Str()), ("Port", Int()), ("Kind", OneOf(null, "A", "B"))).Require("Name");

    [Theory]
    [InlineData("[{\"Name\":\"a\",\"Port\":80,\"Kind\":\"A\"}]", null, null)]
    [InlineData("{}", "", "expected an array, not an object.")]
    [InlineData("[{\"Name\":1}]", "/0/Name", "expected a string, not an integer.")]
    [InlineData("[{\"Name\":\"a\",\"Port\":\"80\"}]", "/0/Port", "expected an integer, not a string.")]
    [InlineData("[{\"Name\":\"a\",\"Port\":1.5}]", "/0/Port", "expected an integer, not a number.")]
    [InlineData("[{\"Name\":\"a\",\"Kind\":\"C\"}]", "/0/Kind", "must be one of A, B.")]
    [InlineData("[{\"Name\":\"a\",\"Kind\":\"a\"}]", "/0/Kind", "must be one of A, B.")]
    [InlineData("[{\"Port\":80}]", "/0", "needs 'Name'.")]
    [InlineData("[{\"Name\":null}]", "/0", "needs 'Name'.")]
    [InlineData("[{\"name\":\"a\"}]", "/0/name", "is not a key this object takes. Did you mean 'Name'?")]
    [InlineData("[{\"Name\":\"a\",\"x/y~z\":1}]", "/0/x~1y~0z", "is not a key this object takes.")]
    public void Json_IsReportedAtThePointer_OfEachViolation(string json, string pointer, string message)
    {
        var violations = Check(ArrayOf(Item), json);

        if (pointer == null) { violations.ShouldBeEmpty(); return; }

        violations.ShouldContain(new SchemaViolation(pointer, message));
    }

    [Fact]
    public void NullPropertyValues_AreUnset_AndOptionalOnes_AreAccepted()
    {
        Check(ArrayOf(Item), "[{\"Name\":\"a\",\"Port\":null,\"Kind\":null}]").ShouldBeEmpty();
        Check(ArrayOf(Item), "[null]").ShouldHaveSingleItem().ShouldBe(new SchemaViolation("/0", "expected an object, not null."));
    }

    [Fact]
    public void CaseInsensitiveObjects_MatchKeysAndRequiredKeys_InAnyCase()
    {
        var schema = Item.IgnoringCase();

        Check(schema, "{\"NAME\":\"a\",\"port\":1}").ShouldBeEmpty();
        Check(schema, "{\"other\":1}").ShouldContain(new SchemaViolation("", "needs 'Name'."));
    }

    [Fact]
    public void CaseInsensitiveEnums_MatchInAnyCase()
    {
        Check(OneOf(null, "InlineYaml").IgnoringCase(), "\"inlineyaml\"").ShouldBeEmpty();
        Check(OneOf(null, "InlineYaml"), "\"inlineyaml\"").ShouldHaveSingleItem();
    }

    [Fact]
    public void AVariableInsideAString_SkipsItsEnum_ButNotItsType()
    {
        Check(OneOf(null, "A", "B"), "\"#{Kind}\"").ShouldBeEmpty();
        Check(Int(), "\"#{Port}\"").ShouldHaveSingleItem().Message.ShouldStartWith("expected an integer, not a string.");
    }

    [Fact]
    public void Maps_CheckEveryValue_AndOpenObjects_TakeUnlistedKeys()
    {
        Check(MapOf(Str()), "{\"a\":\"1\",\"b\":2}").ShouldHaveSingleItem().ShouldBe(new SchemaViolation("/b", "expected a string, not an integer."));
        Check(Obj(("a", Str())).Opened(), "{\"a\":\"1\",\"b\":2}").ShouldBeEmpty();
    }

    [Theory]
    [InlineData("\"80\"", null)]
    [InlineData("80", null)]
    [InlineData("true", "expected a string or an integer, not a boolean.")]
    public void AnyOf_TakesEitherKind_AndNamesBothWhenNeither(string json, string message)
    {
        var violations = Check(StrOrInt(), json);

        if (message == null) violations.ShouldBeEmpty();
        else violations.ShouldHaveSingleItem().Message.ShouldBe(message);
    }

    [Fact]
    public void AnyOf_OfTheSameKind_ReportsTheClosestAlternative()
    {
        var schema = Any(null, Obj(("a", Str())).Require("a"), Obj(("b", Str()), ("c", Str())).Require("b", "c"));

        Check(schema, "{\"b\":\"1\"}").ShouldHaveSingleItem().ShouldBe(new SchemaViolation("", "needs 'c'."));
    }

    [Fact]
    public void EveryViolation_IsCollected_UpToTheWorkBound()
    {
        Check(ArrayOf(Str()), "[" + string.Join(",", Enumerable.Repeat("1", 50)) + "]").Count.ShouldBe(50);
        Check(ArrayOf(Str()), "[" + string.Join(",", Enumerable.Repeat("1", 2000)) + "]").Count.ShouldBe(PropertySchemaChecker.MaxCollected);
    }

    [Theory]
    [InlineData("\"\"", "must not be empty.")]
    [InlineData("\"a\"", null)]
    [InlineData("\"#{X}\"", null)]
    public void MinLength_RefusesAnEmptyString(string json, string message)
    {
        var violations = Check(Str().NonEmpty(), json);

        if (message == null) violations.ShouldBeEmpty();
        else violations.ShouldHaveSingleItem().Message.ShouldBe(message);
    }

    [Theory]
    [InlineData("false", null)]
    [InlineData("\"false\"", null)]
    [InlineData("true", "must be one of false, False.")]
    [InlineData("\"yes\"", "must be one of false, False.")]
    public void Enums_TakeBooleansAndStrings(string json, string message)
    {
        var violations = Check(new PropertySchema { Enum = [false, "False"], CaseInsensitive = true }, json);

        if (message == null) violations.ShouldBeEmpty();
        else violations.ShouldHaveSingleItem().Message.ShouldBe(message);
    }

    [Theory]
    [InlineData("integer", "\"#{Port}\"", "expected an integer, not a string. Write the variable without quotes.")]
    [InlineData("boolean", "\"#{On}\"", "expected a boolean, not a string. Write the variable without quotes.")]
    [InlineData("integer", "\"80\"", "expected an integer, not a string.")]
    public void AQuotedVariable_WhereANumberOrBooleanGoes_SaysToUnquoteIt(string type, string json, string message)
    {
        Check(new PropertySchema { Type = type }, json).ShouldHaveSingleItem().Message.ShouldBe(message);
    }

    [Fact]
    public void AMessage_NeverQuotesTheValue()
    {
        var violations = Check(ArrayOf(Item), "[{\"Name\":\"s3cr3t\",\"Port\":\"hunter2\",\"Kind\":\"t0ken\"}]");

        violations.Count.ShouldBe(2);
        violations.ShouldAllBe(v => !v.Message.Contains("hunter2") && !v.Message.Contains("t0ken") && !v.Message.Contains("s3cr3t"));
    }

    [Theory]
    [InlineData("a: 1\n---\nb: 2\n", null)]
    [InlineData("# only a comment\n", null)]
    [InlineData("- a\n- b\n", "document 1")]
    [InlineData("a: 1\n---\n- b\n", "document 2")]
    [InlineData("a: [1, 2", null)]
    public void Yaml_ChecksTheRootOfEachDocument(string yaml, string pointer)
    {
        var violations = PropertySchemaChecker.CheckYamlRoots(AnyObject("values"), yaml);

        if (pointer == null) violations.ShouldBeEmpty();
        else violations.ShouldHaveSingleItem().ShouldBe(new SchemaViolation(pointer, "expected an object, not an array."));
    }

    private static IReadOnlyList<SchemaViolation> Check(PropertySchema schema, string json)
    {
        using var document = JsonDocument.Parse(json);

        return PropertySchemaChecker.CheckJson(schema, document.RootElement);
    }
}
