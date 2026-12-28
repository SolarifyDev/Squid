using System.Linq;
using Squid.Core.Persistence.Entities.Apps;
using Squid.Core.Services.Apps.Setups;
using Squid.Message.Enums.Apps;

namespace Squid.UnitTests.Services.Apps.Setups;

public class AppSetupChecklistTests
{
    [Theory]
    [InlineData(AppSetupStep.Prepare, AppSetupStatus.Queued, null, "prepare Active [cancel], deploy Pending []")]
    [InlineData(AppSetupStep.Prepare, AppSetupStatus.Running, null, "prepare Active [cancel], deploy Pending []")]
    [InlineData(AppSetupStep.Prepare, AppSetupStatus.Failed, null, "prepare Failed [], deploy Pending []")]
    [InlineData(AppSetupStep.Prepare, AppSetupStatus.Cancelled, null, "prepare Cancelled [], deploy Pending []")]
    [InlineData(AppSetupStep.Publish, AppSetupStatus.Running, null, "prepare Active [], deploy Pending []")]
    [InlineData(AppSetupStep.Publish, AppSetupStatus.Failed, null, "prepare Failed [], deploy Pending []")]
    [InlineData(AppSetupStep.Verify, AppSetupStatus.Waiting, "Pending", "prepare Done [], deploy Active [cancel]")]
    [InlineData(AppSetupStep.Verify, AppSetupStatus.Waiting, "Executing", "prepare Done [], deploy Active [cancel]")]
    [InlineData(AppSetupStep.Verify, AppSetupStatus.Waiting, "Paused", "prepare Done [], deploy NeedsPerson [open_task cancel]")]
    [InlineData(AppSetupStep.Verify, AppSetupStatus.Waiting, "Cancelling", "prepare Done [], deploy Active []")]
    [InlineData(AppSetupStep.Verify, AppSetupStatus.Queued, "Success", "prepare Done [], deploy Active []")]
    [InlineData(AppSetupStep.Verify, AppSetupStatus.Waiting, null, "prepare Done [], deploy Active []")]
    [InlineData(AppSetupStep.Verify, AppSetupStatus.Succeeded, "Success", "prepare Done [], deploy Done []")]
    [InlineData(AppSetupStep.Verify, AppSetupStatus.Failed, "Failed", "prepare Done [], deploy Failed []")]
    [InlineData(AppSetupStep.Verify, AppSetupStatus.Cancelled, "Cancelled", "prepare Done [], deploy Cancelled []")]
    public void EveryPlaceOfARun_SaysHowFarItIs_AndWhatCanBeDone(AppSetupStep step, AppSetupStatus status, string taskState, string expected)
    {
        var items = AppSetupChecklist.Of(new AppSetupState(new AppSetupRun { Step = step, Status = status }, null, taskState));

        string.Join(", ", items.Select(i => $"{i.Code} {i.State} [{string.Join(' ', i.Actions)}]")).ShouldBe(expected);
    }
}
