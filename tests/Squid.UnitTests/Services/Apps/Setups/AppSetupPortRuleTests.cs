using System.Collections.Generic;
using System.Linq;
using Squid.Core.Services.Apps.Setups;
using Squid.Message.Models.Publishing;

namespace Squid.UnitTests.Services.Apps.Setups;

public class AppSetupPortRuleTests
{
    [Theory]
    [InlineData("1", "1", true)]
    [InlineData("1,2", "2,1", true)]
    [InlineData("1,2", "1", false)]     // the other one said nothing
    [InlineData("1", "1,2", false)]     // the deployment does not name the other one
    [InlineData("1", "2", false)]
    [InlineData("", "1", false)]        // by role: which servers it went to is not kept
    [InlineData("", "", false)]
    public void EveryServerOfTheDeployment_HasToReport(string servers, string reported, bool expected) =>
        AppSetupPortRule.AllReported(Ids(reported).Select(id => new PublishOutcome { MachineId = id }).ToList(), Ids(servers)).ShouldBe(expected);

    [Theory]
    [InlineData("1", 1)]
    [InlineData("65535", 65535)]
    [InlineData("0", null)]
    [InlineData("65536", null)]
    [InlineData("-1", null)]
    [InlineData("+80", null)]
    [InlineData(" 80", null)]
    [InlineData("80.0", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void OnlyAWholePort_IsOne(string text, int? expected) => AppSetupPortRule.Port(text).ShouldBe(expected);

    private static HashSet<int> Ids(string text) => text.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(int.Parse).ToHashSet();
}
