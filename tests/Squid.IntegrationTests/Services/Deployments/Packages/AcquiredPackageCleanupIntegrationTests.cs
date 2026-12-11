using Squid.Core.Persistence.Db;
using Squid.Core.Services.Deployments.ServerTask;
using Squid.Core.Services.DeploymentExecution.Packages;
using Squid.Core.Services.DeploymentExecution.Packages.Cleanup;
using Squid.IntegrationTests.Helpers;

namespace Squid.IntegrationTests.Services.Deployments.Packages;

/// <summary>
/// Integration tier on the real Postgres schema: the sweep reads each folder's deployment and that deployment's server task, and removes only the folders of
/// deployments that have ended or no longer exist. A folder of its own root, so it never touches the real <c>squid-packages</c> folder other tests use.
/// </summary>
public class AcquiredPackageCleanupIntegrationTests : IntegrationTestBase<AcquiredPackageCleanupIntegrationTests>, IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"squid-it-acquired-{Guid.NewGuid():N}");

    public AcquiredPackageCleanupIntegrationTests() : base("AcquiredPackageCleanup", "squid_it_acquired_package_cleanup")
    {
    }

    void IDisposable.Dispose()
    {
        Dispose();

        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private async Task<int> SeedDeploymentAsync(string taskState)
    {
        var deploymentId = 0;

        await Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            var builder = new TestDataBuilder(repository, unitOfWork);
            var task = await builder.CreateServerTaskAsync(taskState);
            var deployment = await builder.CreateDeploymentAsync(projectId: 1, environmentId: 1, releaseId: 1, taskId: task.Id);

            deploymentId = deployment.Id;
        });

        return deploymentId;
    }

    private string SeedFolder(int deploymentId, TimeSpan age)
    {
        var folder = Path.Combine(_root, deploymentId.ToString());
        var copy = Path.Combine(folder, "abc123");

        Directory.CreateDirectory(copy);
        File.WriteAllText(Path.Combine(copy, "Acme.Web.1.0.0.zip"), "bytes");
        Directory.SetLastWriteTimeUtc(folder, DateTime.UtcNow - age);

        return folder;
    }

    private Task<int> SweepAsync() => Run<IRepository, int>(repository => new AcquiredPackageCleaner(repository, _root).SweepEndedAsync(CancellationToken.None));

    [Theory]
    [InlineData(TaskState.Success, false)]
    [InlineData(TaskState.Failed, false)]
    [InlineData(TaskState.Cancelled, false)]
    [InlineData(TaskState.TimedOut, false)]
    [InlineData(TaskState.Pending, true)]
    [InlineData(TaskState.Executing, true)]
    [InlineData(TaskState.Paused, true)]
    [InlineData(TaskState.Cancelling, true)]
    public async Task Sweep_RemovesAFolderOnlyWhenItsDeploymentsTaskHasEnded(string taskState, bool kept)
    {
        var deploymentId = await SeedDeploymentAsync(taskState);
        var folder = SeedFolder(deploymentId, TimeSpan.FromHours(2));

        var removed = await SweepAsync();

        Directory.Exists(folder).ShouldBe(kept);
        removed.ShouldBe(kept ? 0 : 1);
    }

    [Fact]
    public async Task Sweep_RemovesTheFolderOfADeploymentThatDoesNotExist_ButNotAFolderThatIsNotADeploymentId()
    {
        var orphan = SeedFolder(int.MaxValue - 1, TimeSpan.FromHours(2));
        var foreign = Path.Combine(_root, "not-a-deployment");

        Directory.CreateDirectory(foreign);
        Directory.SetLastWriteTimeUtc(foreign, DateTime.UtcNow.AddDays(-3));

        await SweepAsync();

        Directory.Exists(orphan).ShouldBeFalse();
        Directory.Exists(foreign).ShouldBeTrue();
    }

    [Fact]
    public async Task Sweep_KeepsARecentlyWrittenFolder_EvenWhenItsDeploymentEnded()
    {
        var deploymentId = await SeedDeploymentAsync(TaskState.Success);
        var folder = SeedFolder(deploymentId, TimeSpan.FromMinutes(5));

        await SweepAsync();

        Directory.Exists(folder).ShouldBeTrue("an id a deployment of another database on this host may be using right now must not lose its package");
    }

    [Fact]
    public async Task Sweep_ThroughTheContainer_ResolvesTheCleanerOnTheRealStorageRoot()
    {
        var resolved = await Run<IAcquiredPackageCleaner, IAcquiredPackageCleaner>(cleaner => Task.FromResult(cleaner));

        resolved.ShouldBeOfType<AcquiredPackageCleaner>();
        PackageAcquisitionServiceExtensions.BuildPackageStorageRoot().ShouldEndWith("squid-packages");
    }
}
