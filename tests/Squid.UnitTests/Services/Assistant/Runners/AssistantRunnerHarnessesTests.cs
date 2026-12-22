using System.Linq;
using Squid.Core.Services.Assistant.Runners;
using Squid.Message.Models.Assistant.Runners;

namespace Squid.UnitTests.Services.Assistant.Runners;

public class AssistantRunnerHarnessesTests
{
    [Fact]
    public void WhatARunnerReports_IsCutToWhatIsStorable()
    {
        var reported = Enumerable.Range(0, AssistantRunnerLimits.MaxHarnesses + 10).Select(i => new AssistantRunnerHarnessDto { Id = $"h{i}", DisplayName = new string('x', 500), Version = "1.\n0", Ready = false, Problem = "not\u0007 signed in" }).Append(new AssistantRunnerHarnessDto { Id = " " }).Append(null).ToList();

        var clean = AssistantRunnerHarnesses.Clean(reported);

        clean.Count.ShouldBe(AssistantRunnerLimits.MaxHarnesses);
        clean[0].DisplayName.Length.ShouldBe(AssistantRunnerLimits.MaxNameLength);
        clean[0].Version.ShouldBe("1.0");
        clean[0].Problem.ShouldBe("not signed in");
    }

    [Fact]
    public void AReadyHarness_CarriesNoProblem()
    {
        var clean = AssistantRunnerHarnesses.Clean([new AssistantRunnerHarnessDto { Id = "antigravity", DisplayName = "Antigravity", Version = "1.5.31", Ready = true, Problem = "ignored" }]);

        clean.Single().Problem.ShouldBeNull();
    }

    [Theory]
    [InlineData("sign-in", false, "sign-in")]
    [InlineData("check", false, "check")]
    [InlineData("install-adapter", false, "install-adapter")]
    [InlineData("check; rm -rf ~", false, null)]
    [InlineData("Sign-In", false, null)]
    [InlineData(null, false, null)]
    [InlineData("sign-in", true, null)]
    public void TheStepToTake_IsOneSquidKnows_AndOnlyForAHarnessThatIsNotReady(string reported, bool ready, string expected)
    {
        var clean = AssistantRunnerHarnesses.Clean([new AssistantRunnerHarnessDto { Id = "codex", Ready = ready, Action = reported }]);

        clean.Single().Action.ShouldBe(expected, "a client turns it into a command a person copies, so no other text may reach it");
    }

    [Fact]
    public void TheyRoundTrip_AndOneIsFoundByItsExactId()
    {
        var json = AssistantRunnerHarnesses.Serialize(AssistantRunnerHarnesses.Clean([new AssistantRunnerHarnessDto { Id = "antigravity", DisplayName = "Antigravity", Version = "1.5.31", Ready = true }]));

        AssistantRunnerHarnesses.Find(json, "antigravity").DisplayName.ShouldBe("Antigravity");
        AssistantRunnerHarnesses.Find(json, "Antigravity").ShouldBeNull();
        AssistantRunnerHarnesses.Find(json, null).ShouldBeNull();
        json.ShouldContain("\"displayName\"");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("{\"a\":1}")]
    public void WhatCannotBeRead_IsNoHarnesses(string json)
    {
        AssistantRunnerHarnesses.Parse(json).ShouldBeEmpty();
    }
}
