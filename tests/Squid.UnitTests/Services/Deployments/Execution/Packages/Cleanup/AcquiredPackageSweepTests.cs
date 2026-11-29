using Squid.Core.Services.Deployments.ServerTask;
using Squid.Core.Services.DeploymentExecution.Packages.Cleanup;

namespace Squid.UnitTests.Services.Deployments.Execution.Packages.Cleanup;

public class AcquiredPackageSweepTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);

    private static AcquiredPackageFolder Folder(int deploymentId, TimeSpan age) => new(deploymentId, $"/tmp/squid-packages/{deploymentId}", Now - age);

    [Theory]
    [InlineData(TaskState.Success, true)]
    [InlineData(TaskState.Failed, true)]
    [InlineData(TaskState.Cancelled, true)]
    [InlineData(TaskState.TimedOut, true)]
    [InlineData(TaskState.Pending, false)]
    [InlineData(TaskState.Executing, false)]
    [InlineData(TaskState.Paused, false)]
    [InlineData(TaskState.Cancelling, false)]
    public void OldFolder_IsRemovedOnlyWhenItsDeploymentHasEnded(string state, bool removed)
    {
        var folder = Folder(7, TimeSpan.FromHours(2));

        var removable = AcquiredPackageSweep.SelectRemovable([folder], new Dictionary<int, string> { [7] = state }, Now);

        removable.Contains(folder).ShouldBe(removed);
    }

    [Fact]
    public void OldFolder_OfADeploymentThatNoLongerExists_IsRemoved()
    {
        var folder = Folder(8, TimeSpan.FromHours(2));

        AcquiredPackageSweep.SelectRemovable([folder], new Dictionary<int, string>(), Now).ShouldBe([folder]);
    }

    [Theory]
    [InlineData(TaskState.Success)]
    [InlineData(null)]
    public void FolderWrittenWithinTheMinimumAge_IsKept_EvenWhenItsDeploymentEndedOrIsUnknown(string state)
    {
        var folder = Folder(9, AcquiredPackageSweep.MinimumAge - TimeSpan.FromMinutes(1));
        var states = state == null ? new Dictionary<int, string>() : new Dictionary<int, string> { [9] = state };

        AcquiredPackageSweep.SelectRemovable([folder], states, Now).ShouldBeEmpty();
    }

    [Fact]
    public void MinimumAge_IsOneHour()
    {
        AcquiredPackageSweep.MinimumAge.ShouldBe(TimeSpan.FromHours(1));
    }
}
