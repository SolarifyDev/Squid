using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Deployments.Interruptions;
using Squid.Message.Enums.Deployments;

namespace Squid.UnitTests.Services.Deployments.Interruptions;

public class InterruptionDtoMapperTests
{
    [Theory]
    [InlineData(InterruptionAccess.Denied, false, false)]
    [InlineData(InterruptionAccess.Unrestricted, true, false)]
    [InlineData(InterruptionAccess.TeamMember, true, false)]
    [InlineData(InterruptionAccess.AdministratorOverride, true, true)]
    public void ToDto_ShowsWhatTheCallerMayDo(InterruptionAccess access, bool canTakeResponsibility, bool isAdministratorOverride)
    {
        var dto = InterruptionDtoMapper.ToDto(new DeploymentInterruption { Id = 4, ServerTaskId = 9 }, access);

        dto.CanTakeResponsibility.ShouldBe(canTakeResponsibility);
        dto.IsAdministratorOverride.ShouldBe(isAdministratorOverride);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("Proceed", false)]
    public void ToDto_CopiesTheInterruption_AndIsPendingUntilResolved(string resolution, bool isPending)
    {
        var interruption = new DeploymentInterruption { Id = 4, ServerTaskId = 9, InterruptionType = InterruptionType.GuidedFailure, StepName = "step", ActionName = "action", MachineName = "web-1", ResponsibleUserId = "7", ResponsibleTeamIds = "[3]", Resolution = resolution, FormJson = "{\"elements\":[]}" };

        var dto = InterruptionDtoMapper.ToDto(interruption, InterruptionAccess.Unrestricted);

        (dto.Id, dto.ServerTaskId, dto.InterruptionType, dto.StepName, dto.ActionName, dto.MachineName, dto.ResponsibleUserId, dto.ResponsibleTeamIds).ShouldBe((4, 9, InterruptionType.GuidedFailure, "step", "action", "web-1", "7", "[3]"));
        dto.IsPending.ShouldBe(isPending);
        dto.Form.ShouldNotBeNull();
    }
}
