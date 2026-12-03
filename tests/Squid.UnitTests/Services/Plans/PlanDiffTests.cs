using System.Linq;
using Squid.Core.Services.Plans;
using Squid.Message.Attributes;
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
    }

    public sealed class Child
    {
        public int Count { get; set; }

        public string Label { get; set; }

        [SecretField]
        public string Token { get; set; }
    }
}
