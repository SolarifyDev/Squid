using System.Linq;
using Squid.Api.Mcp;
using Squid.Message.Commands.Machine;
using Squid.Message.Enums.Machines;
using Squid.Message.Enums.Plans;
using Squid.Message.Models.Plans;
using Squid.Message.Requests.Machines;

namespace Squid.UnitTests.Mcp;

/// <summary>What an agent is told to do after it sent an agent upgrade, and after each wait for one.</summary>
public class McpUpgradeNextStepsTests
{
    private static readonly DateTimeOffset Before = new(2026, 11, 1, 8, 0, 0, 123, TimeSpan.Zero);

    [Theory]
    [InlineData(MachineUpgradeStatus.Initiated, true)]
    [InlineData(MachineUpgradeStatus.Upgraded, false)]
    [InlineData(MachineUpgradeStatus.AlreadyUpToDate, false)]
    public void AnUpgradeThatStillRuns_IsToBeWaitedFor_AfterTheOneBefore(MachineUpgradeStatus status, bool waits)
    {
        var next = McpNextSteps.ForApplied(Applied(new UpgradeMachineResponseData { MachineId = 7, Status = status, PreviousStartedAt = Before }, new UpgradeMachineResponseData { MachineId = 8, Status = status }));

        next.Contains($"squid_wait_upgrade: machineId 7, afterStartedAt {Before:O}; machineId 8.").ShouldBe(waits, next);
    }

    [Theory]
    [InlineData(MachineUpgradeState.Running, true, "Tell the user what the upgrade is doing")]
    [InlineData(MachineUpgradeState.Starting, true, "Tell the user what the upgrade is doing")]
    [InlineData(MachineUpgradeState.NotReported, true, "no later upgrade")]
    [InlineData(MachineUpgradeState.Finished, false, "The upgrade ended: ROLLED_BACK")]
    public void EachAnswer_SaysWhetherToWaitOn_WithTheSameArguments(MachineUpgradeState state, bool again, string says)
    {
        var next = McpNextSteps.ForRead(new MachineUpgradeProgressDto { MachineId = 7, State = state, Status = "ROLLED_BACK", AfterStartedAt = Before });

        next.ShouldContain(says);
        next.Contains($"call squid_wait_upgrade again with machineId 7, afterStartedAt {Before:O}").ShouldBe(again);
    }

    private static ApplyPlanResultDto Applied(params object[] data) => new() { Status = PlanApplyStatus.Applied, Operations = data.Select(d => new PlanOperationResultDto { Data = d }).ToList() };
}
