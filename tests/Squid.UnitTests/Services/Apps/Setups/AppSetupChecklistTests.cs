using System.Linq;
using Squid.Core.Persistence.Entities.Apps;
using Squid.Core.Services.Apps.Setups;
using Squid.Message.Enums.Apps;

namespace Squid.UnitTests.Services.Apps.Setups;

public class AppSetupChecklistTests
{
    // Only a run from a repository shows the fetch, and it still shows it, done, once it is over.
    [Theory]
    [InlineData(AppSetupStep.Fetch, AppSetupStatus.Queued, null, "fetch Active [cancel], prepare Pending [], deploy Pending []")]
    [InlineData(AppSetupStep.Fetch, AppSetupStatus.Failed, null, "fetch Failed [], prepare Pending [], deploy Pending []")]
    [InlineData(AppSetupStep.Prepare, AppSetupStatus.Running, null, "fetch Done [], prepare Active [cancel], deploy Pending []")]
    [InlineData(AppSetupStep.Verify, AppSetupStatus.Succeeded, "Success", "fetch Done [], prepare Done [], deploy Done []")]
    public void ARunFromARepository_FetchesFirst(AppSetupStep step, AppSetupStatus status, string taskState, string expected) => Describe(new AppSetupRun { Step = step, Status = status, Source = "{}" }, taskState).ShouldBe(expected);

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
        Describe(new AppSetupRun { Step = step, Status = status }, taskState).ShouldBe(expected);
    }

    private static string Describe(AppSetupRun run, string taskState) => string.Join(", ", AppSetupChecklist.Of(new AppSetupState(run, null, taskState)).Select(i => $"{i.Code} {i.State} [{string.Join(' ', i.Actions)}]"));
}
