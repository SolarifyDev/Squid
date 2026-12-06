using System.Linq;
using Squid.Core.Services.Plans;
using Squid.Message.Attributes;
using Squid.Message.Commands.Deployments.Variable;
using Squid.Message.Models.Deployments.Variable;
using Squid.Message.Models.Plans;

namespace Squid.UnitTests.Services.Plans;

public class PlanDiffTests
{
    [Fact]
    public void Update_ListsOnlyTheFieldsThatDiffer_WithBothValues()
    {
        var diff = PlanDiff.Compute(new Current { Id = 4, Name = "Dev", SortOrder = 1, Tags = ["a"] }, new Request { Id = 4, Name = "Development", SortOrder = 1, Tags = ["a"] }, ["Id"], deletes: false);

        diff.Available.ShouldBeTrue();
        diff.Changes.Select(Describe).ShouldBe(["/name: \"Dev\" -> \"Development\""]);
    }

    [Fact]
    public void RouteIdsAndTheSpace_AreNeverListed()
    {
        var diff = PlanDiff.Compute(new Current { Id = 4, SpaceId = 1 }, new Request { Id = 9, SpaceId = 2 }, ["Id"], deletes: false);

        diff.Changes.ShouldBeEmpty();
    }

    [Fact]
    public void ArraysAreComparedWhole_AndObjectsFieldByField()
    {
        var diff = PlanDiff.Compute(new Current { Tags = ["a", "b"], Child = new Child { Count = 1, Label = "x" } }, new Request { Tags = ["b", "a"], Child = new Child { Count = 2, Label = "x" } }, [], deletes: false);

        diff.Changes.Select(c => c.Path).ShouldBe(["/tags", "/child/count"]);
    }

    [Fact]
    public void ASecretSent_IsListedAsSet_WithoutAnyValue()
    {
        var diff = PlanDiff.Compute(new Current { Name = "Dev" }, new Request { Name = "Dev", Password = "hunter2" }, [], deletes: false);

        var change = diff.Changes.ShouldHaveSingleItem();
        change.Path.ShouldBe("/password");
        change.IsSecret.ShouldBeTrue();
        change.Current.ShouldBeNull();
        change.Requested.ShouldBeNull();
    }

    [Fact]
    public void ASecretLeftOut_IsNotAChange_AndASecretInsideAnArrayReadsAsNull()
    {
        var diff = PlanDiff.Compute(new Current { Children = [new Child { Label = "a" }] }, new Request { Children = [new Child { Label = "a", Token = "t0ken" }] }, [], deletes: false);

        var change = diff.Changes.ShouldHaveSingleItem();
        change.Path.ShouldBe("/children");
        change.Requested!.Value.GetRawText().ShouldNotContain("t0ken");
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("s3-secret-value", true)]
    public void ASecretMap_IsListedAsSet_OnlyWhenOneOfItsValuesIsSent(string sent, bool listed)
    {
        var secrets = sent == null ? new Dictionary<string, string>() : new Dictionary<string, string> { ["secretAccessKey"] = sent };

        var diff = PlanDiff.Compute(new Current { Name = "Dev" }, new Request { Name = "Dev", Secrets = secrets }, [], deletes: false);

        diff.Changes.Select(c => (c.Path, c.IsSecret, c.Requested)).ShouldBe(listed ? [("/secrets", true, (System.Text.Json.JsonElement?)null)] : []);
    }

    [Fact]
    public void TheCurrentSide_NeverShowsASecret()
    {
        var diff = PlanDiff.Compute(new Current { Name = "Dev", Secret = "stored-secret" }, new Request { Id = 1 }, ["Id"], deletes: true);

        diff.Changes.Select(c => c.Path).ShouldNotContain("/secret");
        diff.Changes.ShouldAllBe(c => c.Current == null || !c.Current.Value.GetRawText().Contains("stored-secret"));
    }

    [Fact]
    public void Delete_ListsEveryCurrentField_WithNoRequestedValue()
    {
        var diff = PlanDiff.Compute(new Current { Id = 4, Name = "Dev" }, new Request { Id = 4 }, ["Id"], deletes: true);

        diff.Changes.Select(c => c.Path).ShouldContain("/name");
        diff.Changes.ShouldAllBe(c => c.Requested == null);
    }

    [Fact]
    public void AWrappedRead_IsComparedWithTheWrappedResource()
    {
        var diff = PlanDiff.Compute(new Wrapper { Resource = new Current { Name = "Dev" } }, new Request { Name = "Prod" }, [], deletes: false);

        diff.Changes.Select(Describe).ShouldBe(["/name: \"Dev\" -> \"Prod\""]);
    }

    [Fact]
    public void AVariableSetSave_NeverShowsASensitiveValue_OnEitherSide_ButShowsAPlainOne()
    {
        var current = new VariableSetDto { Id = 3, Variables = [new VariableDto { Name = "Password", Value = "stored-secret", IsSensitive = true }, new VariableDto { Name = "Region", Value = "eu" }] };
        var request = new UpdateVariableSetCommand { Id = 3, Variables = [new VariableModel { Name = "Password", Value = "hunter2", IsSensitive = true }, new VariableModel { Name = "Region", Value = "us" }] };

        var change = PlanDiff.Compute(current, request, ["Id"], deletes: false).Changes.Single(c => c.Path == "/variables");

        change.Requested!.Value.GetRawText().ShouldNotContain("hunter2");
        change.Current!.Value.GetRawText().ShouldNotContain("stored-secret");
        change.Requested.Value.GetRawText().ShouldContain("\"us\"");
        change.Current.Value.GetRawText().ShouldContain("\"eu\"");
    }

    [Fact]
    public void AChangeOnlyToSensitiveValues_IsListedAsSet_WithoutAnyValue()
    {
        var diff = PlanDiff.Compute(new Holder { Items = [new Item { Name = "a", Value = "old", IsSensitive = true }] }, new Holder { Items = [new Item { Name = "a", Value = "new", IsSensitive = true }] }, [], deletes: false);

        var change = diff.Changes.ShouldHaveSingleItem();
        (change.Path, change.IsSecret, change.Current, change.Requested).ShouldBe(("/items", true, null, null));
    }

    [Theory]
    [InlineData("same")]
    [InlineData("other")]
    public void ASensitiveValueSent_IsListedAsSet_WhetherOrNotItEqualsTheStoredOne(string sent)
    {
        // Telling "unchanged" from "changed" would let a caller guess a stored secret one preview at a time.
        var diff = PlanDiff.Compute(new Holder { Items = [new Item { Name = "a", Value = "same", IsSensitive = true }] }, new Holder { Items = [new Item { Name = "a", Value = sent, IsSensitive = true }] }, [], deletes: false);

        var change = diff.Changes.ShouldHaveSingleItem();
        (change.Path, change.IsSecret, change.Current, change.Requested).ShouldBe(("/items", true, null, null));
    }

    [Fact]
    public void ASensitiveValueNotSent_IsNoChange()
    {
        var diff = PlanDiff.Compute(new Holder { Items = [new Item { Name = "a", Value = "same", IsSensitive = true }] }, new Holder { Items = [new Item { Name = "a", Value = "", IsSensitive = true }] }, [], deletes: false);

        diff.Changes.Where(c => c.Current != null || c.Requested != null).SelectMany(c => new[] { c.Current?.GetRawText(), c.Requested?.GetRawText() }).ShouldAllBe(text => text == null || !text.Contains("same"));
    }

    [Fact]
    public void ADelete_NeverListsASensitiveValue()
    {
        var current = new VariableSetDto { Id = 3, Variables = [new VariableDto { Name = "Password", Value = "stored-secret", IsSensitive = true }, new VariableDto { Name = "Region", Value = "eu" }] };

        var diff = PlanDiff.Compute(current, new DeleteVariableSetCommand { Id = 3 }, ["Id"], deletes: true);

        var variables = diff.Changes.Single(c => c.Path == "/variables").Current!.Value.GetRawText();
        variables.ShouldNotContain("stored-secret");
        variables.ShouldContain("\"eu\"");
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void ASensitiveValueOfAnObject_IsListedAsSet_AndShownOnlyWhenNeitherSideIsSensitive(bool sensitive, bool shown)
    {
        var diff = PlanDiff.Compute(new Holder { Single = new Item { Value = "old", IsSensitive = sensitive } }, new Holder { Single = new Item { Value = "new", IsSensitive = sensitive } }, [], deletes: false);

        var change = diff.Changes.ShouldHaveSingleItem();
        change.Path.ShouldBe("/single/value");
        change.IsSecret.ShouldBe(!shown);
        (change.Requested?.GetRawText()).ShouldBe(shown ? "\"new\"" : null);
    }

    [Fact]
    public void Unavailable_SaysWhy()
    {
        var diff = PlanDiff.Unavailable(PlanDiffDto.ReadDenied);

        diff.Available.ShouldBeFalse();
        diff.UnavailableReason.ShouldBe("ReadDenied");
    }

    private static string Describe(PlanFieldChangeDto change) => $"{change.Path}: {change.Current?.GetRawText()} -> {change.Requested?.GetRawText()}";

    public sealed class Wrapper
    {
        public Current Resource { get; set; }

        public int Count { get; set; }
    }

    public sealed class Current
    {
        public int Id { get; set; }

        public int SpaceId { get; set; }

        public string Name { get; set; }

        public int SortOrder { get; set; }

        public List<string> Tags { get; set; }

        public Child Child { get; set; }

        public List<Child> Children { get; set; }

        [SecretField]
        public string Secret { get; set; }
    }

    public sealed class Request
    {
        public int Id { get; set; }

        public int? SpaceId { get; set; }

        public string Name { get; set; }

        public int SortOrder { get; set; }

        public List<string> Tags { get; set; }

        public Child Child { get; set; }

        public List<Child> Children { get; set; }

        [SecretField]
        public string Password { get; set; }

        [SecretField]
        public Dictionary<string, string> Secrets { get; set; }
    }

    public sealed class Holder
    {
        public List<Item> Items { get; set; }

        public Item Single { get; set; }
    }

    public sealed class Item
    {
        public string Name { get; set; }

        [SecretWhen(nameof(IsSensitive))]
        public string Value { get; set; }

        public bool IsSensitive { get; set; }
    }

    public sealed class Child
    {
        public int Count { get; set; }

        public string Label { get; set; }

        [SecretField]
        public string Token { get; set; }
    }
}
