using Squid.Core.Services.DeploymentExecution.Handlers;

namespace Squid.UnitTests.Services.Deployments.Execution.ActionTypes;

public class NearestNameTests
{
    [Theory]
    [InlineData("", "", 0)]
    [InlineData("abc", "", 3)]
    [InlineData("", "abc", 3)]
    [InlineData("kitten", "sitting", 3)]
    [InlineData("Syntax", "syntax", 0)]
    [InlineData("Sytnax", "Syntax", 2)]
    public void Distance_IsTheEditDistance_IgnoringCase(string a, string b, int expected)
    {
        NearestName.Distance(a, b).ShouldBe(expected);
        NearestName.Distance(b, a).ShouldBe(expected);
    }

    [Fact]
    public void Of_PicksTheClosest_ThenTheOrdinalFirstOnATie_AndNullWithoutCandidates()
    {
        NearestName.Of("Replica", ["Replicas", "Namespace"]).ShouldBe("Replicas");
        NearestName.Of("abcde", ["abcdx", "abcda"]).ShouldBe("abcda");
        NearestName.Of("x", []).ShouldBeNull();
    }

    [Theory]
    [InlineData("Squid.Action.Script.Sytnax", "Squid.Action.Script.Syntax")]
    [InlineData("abcdefghij", "abcdefwxyz")]
    [InlineData("abcdefghij", null)]
    [InlineData(null, null)]
    public void Of_SuggestsNothing_WhenTheClosestNeedsMoreEditsThanFortyPercentOfTheName(string name, string expected)
    {
        var candidates = expected == "abcdefwxyz" ? new[] { "abcdefwxyz" } : expected == null ? new[] { "abcdevwxyz", "x" } : new[] { expected, "Unrelated" };

        NearestName.Of(name, candidates).ShouldBe(expected);
    }
}
