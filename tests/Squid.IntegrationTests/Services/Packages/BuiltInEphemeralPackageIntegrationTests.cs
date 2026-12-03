using System.Text;
using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Deployments.ServerTask;
using Squid.Core.Services.Packages.BuiltIn;
using Squid.Core.Services.Packages.BuiltIn.Ephemeral;
using Squid.Core.Services.Packages.BuiltIn.Exceptions;
using Squid.Core.Services.Packages.Storage;
using Squid.IntegrationTests.Helpers;
using Squid.Message.Commands.BuiltInPackages;
using Squid.Message.Commands.PackageStorage;
using Squid.Message.Enums.Deployments;
using Squid.Message.Models.PackageStorage;
using Squid.Message.Requests.BuiltInPackages;

namespace Squid.IntegrationTests.Services.Packages;

/// <summary>
/// Integration tier on the real Postgres schema and the real FileSystem store: the migration, the single UPDATE that releases an ephemeral version's file only when
/// the last deployment using it has ended, the backstop, restoring by pushing the same file, and the owner's hard rule that only the file goes, with every release,
/// deployment, task, log and selected-package row left exactly as it was.
/// </summary>
public class BuiltInEphemeralPackageIntegrationTests : IntegrationTestBase<BuiltInEphemeralPackageIntegrationTests>, IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"squid-it-ephemeral-{Guid.NewGuid():N}");

    public BuiltInEphemeralPackageIntegrationTests() : base("BuiltInEphemeral", "squid_it_builtin_ephemeral")
    {
    }

    void IDisposable.Dispose()
    {
        Dispose();

        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    // === fixtures ===

    private sealed record Setup(int SpaceId, int FeedId);

    private static byte[] Zip(string content)
    {
        using var buffer = new MemoryStream();

        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            var entry = zip.CreateEntry("index.html");

            entry.LastWriteTime = new DateTimeOffset(2024, 1, 2, 3, 4, 6, TimeSpan.Zero);

            using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));

            writer.Write(content);
        }

        return buffer.ToArray();
    }

    private async Task<Setup> SetUpAsync()
    {
        var store = await Run<IPackageStoreService, PackageStoreDto>(s => s.CreateAsync(new CreatePackageStoreCommand { Name = $"Disk {Guid.NewGuid():N}", Kind = "FileSystem", Properties = new Dictionary<string, string> { ["Root"] = _root } }, CancellationToken.None));

        await Run<IPackageStoreService, PackageStoreDto>(s => s.SetDefaultAsync(store.Id, CancellationToken.None));

        var slug = $"s{Guid.NewGuid():N}"[..12];
        var spaceId = 0;

        await Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            var space = new Space { Name = slug, Slug = slug, Json = "{}" };

            await repository.InsertAsync(space);
            await unitOfWork.SaveChangesAsync();

            spaceId = space.Id;
        });

        await Run<IBuiltInFeedProvisioner>(p => p.EnsureAsync(spaceId, CancellationToken.None));

        var feed = await Run<IBuiltInFeedLocator, ExternalFeed>(l => l.GetAsync(spaceId, CancellationToken.None));

        return new Setup(spaceId, feed.Id);
    }

    private Task<PushBuiltInPackageResponseData> PushAsync(Setup setup, string package, string version, byte[] bytes, bool deleteAfterDeploy)
    {
        var command = new PushBuiltInPackageCommand { SpaceId = setup.SpaceId, FileName = "package.zip", PackageId = package, Version = version, DeleteAfterDeploy = deleteAfterDeploy, Content = new MemoryStream(bytes), DeclaredSizeBytes = bytes.Length };

        return Run<IBuiltInPackagePushService, PushBuiltInPackageResponseData>(push => push.PushAsync(command, CancellationToken.None));
    }

    private Task<BuiltInPackage> RowAsync(Setup setup, string package, string version) => Run<IRepository, BuiltInPackage>(r => r.QueryNoTracking<BuiltInPackage>(p => p.FeedId == setup.FeedId && p.PackageId == package && p.Version == version).SingleAsync());

    private Task<bool> FileExistsAsync(BuiltInPackage row) => Run<IPackageBlobStoreRegistry, bool>(async registry => await (await registry.ResolveAsync(row.StoreId, CancellationToken.None)).ExistsAsync(row.BlobKey, CancellationToken.None));

    private sealed record Seeded(int ReleaseId, int DeploymentId, int TaskId);

    // A release selecting the version, with one deployment whose task is in the given state, plus an activity log and a task log row like a real run leaves.
    private async Task<Seeded> DeployAsync(Setup setup, string package, string version, string taskState, int? releaseId = null)
    {
        Seeded seeded = null;

        await Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            var builder = new TestDataBuilder(repository, unitOfWork);

            if (releaseId == null)
            {
                var release = new Release { Version = $"r-{Guid.NewGuid():N}"[..12], ProjectId = 1, SpaceId = setup.SpaceId, LastModifiedDate = DateTimeOffset.UtcNow };

                await repository.InsertAsync(release);
                await unitOfWork.SaveChangesAsync();
                await repository.InsertAsync(new ReleaseSelectedPackage { ReleaseId = release.Id, FeedId = setup.FeedId, ActionName = "Deploy", PackageReferenceName = package, Version = version });
                await unitOfWork.SaveChangesAsync();

                releaseId = release.Id;
            }

            var task = await builder.CreateServerTaskAsync(taskState);
            var deployment = await builder.CreateDeploymentAsync(projectId: 1, environmentId: 1, releaseId: releaseId.Value, taskId: task.Id);

            await repository.InsertAsync(new ActivityLog { ServerTaskId = task.Id, Name = "Deploy", NodeType = DeploymentActivityLogNodeType.Task, StartedAt = DateTimeOffset.UtcNow, LogText = "deployed" });
            await repository.InsertAsync(new ServerTaskLog { ServerTaskId = task.Id, Category = ServerTaskLogCategory.Info, MessageText = "Acquired package", OccurredAt = DateTimeOffset.UtcNow, Source = "test" });
            await unitOfWork.SaveChangesAsync();

            seeded = new Seeded(releaseId.Value, deployment.Id, task.Id);
        });

        return seeded;
    }

    private Task SetTaskStateAsync(int taskId, string state) => Run<IRepository>(r => r.Database.ExecuteSqlInterpolatedAsync($"UPDATE server_task SET state = {state} WHERE id = {taskId}"));

    private Task<int> ReleaseAfterAsync(int deploymentId) => Run<IBuiltInEphemeralPackageService, int>(s => s.ReleaseAfterDeploymentAsync(deploymentId, CancellationToken.None));

    private Task<List<string>> HistoryAsync(int releaseId) => Run<IRepository, List<string>>(r => ReleaseHistorySnapshot.TakeAsync(r, releaseId));

    // === migration ===

    [Fact]
    public async Task Migration_AddsBothColumns_AndAVersionWrittenWithoutThemReadsAsKeptAndStored()
    {
        var setup = await SetUpAsync();

        await Run<IRepository>(r => r.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO builtin_package (space_id, feed_id, package_id, version, file_extension, size_bytes, sha256, store_id, blob_key, published_date, published_by, source) VALUES ({setup.SpaceId}, {setup.FeedId}, 'Legacy', '1.0.0', '.zip', 1, 'aa', 1, 'k', now(), 1, 'api')"));

        var row = await RowAsync(setup, "Legacy", "1.0.0");

        row.DeleteAfterDeploy.ShouldBeFalse();
        row.BlobDeletedDate.ShouldBeNull();
    }

    // === releasing after a deployment ===

    [Theory]
    [InlineData(TaskState.Success)]
    [InlineData(TaskState.Failed)]
    [InlineData(TaskState.Cancelled)]
    public async Task EndedDeployment_RemovesOnlyTheFile_AndLeavesTheVersionAndEveryHistoryRowExactlyAsTheyWere(string outcome)
    {
        var setup = await SetUpAsync();
        var pushed = await PushAsync(setup, "Acme.Web", "1.0.0", Zip("app"), deleteAfterDeploy: true);
        var deployed = await DeployAsync(setup, "Acme.Web", "1.0.0", outcome);
        var before = await RowAsync(setup, "Acme.Web", "1.0.0");
        var historyBefore = await HistoryAsync(deployed.ReleaseId);

        (await ReleaseAfterAsync(deployed.DeploymentId)).ShouldBe(1);

        var after = await RowAsync(setup, "Acme.Web", "1.0.0");

        (await FileExistsAsync(before)).ShouldBeFalse("the stored file is what an ephemeral upload gives back");
        after.BlobDeletedDate.ShouldNotBeNull();
        after.Id.ShouldBe(pushed.Package.Id);
        (after.PackageId, after.Version, after.Sha256, after.ContentFingerprint, after.SizeBytes, after.BlobKey, after.StoreId, after.Facts, after.PublishedDate).ShouldBe((before.PackageId, before.Version, before.Sha256, before.ContentFingerprint, before.SizeBytes, before.BlobKey, before.StoreId, before.Facts, before.PublishedDate), "only blob_deleted_date changes on the version row");

        var historyAfter = await HistoryAsync(deployed.ReleaseId);

        historyAfter.ShouldBe(historyBefore, "the release, its selected packages, deployments, tasks, activity logs, task logs and completions must stay exactly as they were");
        ReleaseHistorySnapshot.Count(historyAfter, "activity").ShouldBe(1);
        ReleaseHistorySnapshot.Count(historyAfter, "tasklog").ShouldBe(1);
        ReleaseHistorySnapshot.Count(historyAfter, "selected").ShouldBe(1);
    }

    [Fact]
    public async Task KeptVersion_IsNeverTouched()
    {
        var setup = await SetUpAsync();

        await PushAsync(setup, "Acme.Web", "1.0.0", Zip("app"), deleteAfterDeploy: false);

        var deployed = await DeployAsync(setup, "Acme.Web", "1.0.0", TaskState.Success);

        (await ReleaseAfterAsync(deployed.DeploymentId)).ShouldBe(0);

        var row = await RowAsync(setup, "Acme.Web", "1.0.0");

        row.BlobDeletedDate.ShouldBeNull();
        (await FileExistsAsync(row)).ShouldBeTrue();
    }

    [Theory]
    [InlineData(TaskState.Pending)]
    [InlineData(TaskState.Executing)]
    [InlineData(TaskState.Paused)]
    [InlineData(TaskState.Cancelling)]
    public async Task AnotherDeploymentOfTheSameRelease_StillRunning_KeepsTheFile_UntilItEnds(string running)
    {
        var setup = await SetUpAsync();

        await PushAsync(setup, "Acme.Web", "1.0.0", Zip("app"), deleteAfterDeploy: true);

        var first = await DeployAsync(setup, "Acme.Web", "1.0.0", TaskState.Success);
        var second = await DeployAsync(setup, "Acme.Web", "1.0.0", running, first.ReleaseId);

        (await ReleaseAfterAsync(first.DeploymentId)).ShouldBe(0, $"a deployment in {running} may still acquire the package");
        (await FileExistsAsync(await RowAsync(setup, "Acme.Web", "1.0.0"))).ShouldBeTrue();

        await SetTaskStateAsync(second.TaskId, TaskState.Success);

        (await ReleaseAfterAsync(second.DeploymentId)).ShouldBe(1, "the last deployment to end releases the file");
        (await ReleaseAfterAsync(first.DeploymentId)).ShouldBe(0, "exactly once");
    }

    [Fact]
    public async Task ADeploymentOfAnotherReleaseSelectingTheVersion_StillRunning_KeepsTheFile()
    {
        var setup = await SetUpAsync();

        await PushAsync(setup, "Acme.Web", "1.0.0", Zip("app"), deleteAfterDeploy: true);

        var ended = await DeployAsync(setup, "Acme.Web", "1.0.0", TaskState.Success);

        await DeployAsync(setup, "Acme.Web", "1.0.0", TaskState.Paused);

        (await ReleaseAfterAsync(ended.DeploymentId)).ShouldBe(0);
    }

    [Fact]
    public async Task ADeploymentWhoseTaskIsNotThereYet_CountsAsRunning()
    {
        var setup = await SetUpAsync();

        await PushAsync(setup, "Acme.Web", "1.0.0", Zip("app"), deleteAfterDeploy: true);

        var ended = await DeployAsync(setup, "Acme.Web", "1.0.0", TaskState.Success);

        await Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) => await new TestDataBuilder(repository, unitOfWork).CreateDeploymentAsync(projectId: 1, environmentId: 1, releaseId: ended.ReleaseId, taskId: int.MaxValue - 7));

        (await ReleaseAfterAsync(ended.DeploymentId)).ShouldBe(0, "a deployment being created has no task yet and may still acquire the package");
    }

    // A selection whose reference name is not a package id (a variable, an imported Octopus release, a release created through the API) could never have delivered
    // any built-in package: the acquisition fetches the package by that very name. Its deployment ending must not take the file of another package that only
    // shares the version and is still waiting for its own first deployment.
    [Theory]
    [InlineData("#{AppPackage}")]
    [InlineData("")]
    public async Task EndedDeployment_OfASelectionNamingNoPackage_LeavesOtherPackagesOfTheSameVersionStored(string referenceName)
    {
        var setup = await SetUpAsync();

        await PushAsync(setup, "Acme.Web", "1.0.0", Zip("web"), deleteAfterDeploy: true);
        await PushAsync(setup, "Acme.Api", "1.0.0", Zip("api"), deleteAfterDeploy: true);

        var unrelated = await DeployAsync(setup, referenceName, "1.0.0", TaskState.Failed);

        (await ReleaseAfterAsync(unrelated.DeploymentId)).ShouldBe(0, "the ended deployment used no built-in package");

        foreach (var package in new[] { "Acme.Web", "Acme.Api" })
        {
            var row = await RowAsync(setup, package, "1.0.0");

            row.BlobDeletedDate.ShouldBeNull($"{package} 1.0.0 was never deployed, so its file must stay for its own deployment");
            (await FileExistsAsync(row)).ShouldBeTrue();
        }
    }

    [Fact]
    public async Task EndedDeployment_ReleasesOnlyThePackagesItSelected_NotAnotherPackageOfTheSameVersion()
    {
        var setup = await SetUpAsync();

        await PushAsync(setup, "Acme.Web", "1.0.0", Zip("web"), deleteAfterDeploy: true);
        await PushAsync(setup, "Acme.Api", "1.0.0", Zip("api"), deleteAfterDeploy: true);

        var deployed = await DeployAsync(setup, "acme.web", "1.0.0", TaskState.Success);

        (await ReleaseAfterAsync(deployed.DeploymentId)).ShouldBe(1, "the reference name names the package regardless of casing, as the acquisition reads it");
        (await RowAsync(setup, "Acme.Web", "1.0.0")).BlobDeletedDate.ShouldNotBeNull();
        (await RowAsync(setup, "Acme.Api", "1.0.0")).BlobDeletedDate.ShouldBeNull();
    }

    [Fact]
    public async Task TwoDeploymentsEndingTogether_ReleaseTheFileExactlyOnce()
    {
        var setup = await SetUpAsync();

        await PushAsync(setup, "Acme.Web", "1.0.0", Zip("app"), deleteAfterDeploy: true);

        var first = await DeployAsync(setup, "Acme.Web", "1.0.0", TaskState.Success);
        var second = await DeployAsync(setup, "Acme.Web", "1.0.0", TaskState.Failed, first.ReleaseId);

        var results = await Task.WhenAll(ReleaseAfterAsync(first.DeploymentId), ReleaseAfterAsync(second.DeploymentId));

        results.Sum().ShouldBe(1);
    }

    [Fact]
    public async Task AFileSharedWithAKeptVersion_StaysInTheStore()
    {
        var setup = await SetUpAsync();
        var bytes = Zip("shared");

        await PushAsync(setup, "Acme.Kept", "1.0.0", bytes, deleteAfterDeploy: false);
        await PushAsync(setup, "Acme.Web", "1.0.0", bytes, deleteAfterDeploy: true);

        var deployed = await DeployAsync(setup, "Acme.Web", "1.0.0", TaskState.Success);

        (await ReleaseAfterAsync(deployed.DeploymentId)).ShouldBe(1);
        (await FileExistsAsync(await RowAsync(setup, "Acme.Kept", "1.0.0"))).ShouldBeTrue("blobs are named by content: the kept version still needs it");
    }

    // === the backstop ===

    [Fact]
    public async Task Backstop_RemovesOnlyOldEphemeralFilesNoRunningDeploymentUses()
    {
        var setup = await SetUpAsync();

        await PushAsync(setup, "Acme.Old", "1.0.0", Zip("old"), deleteAfterDeploy: true);
        await PushAsync(setup, "Acme.New", "1.0.0", Zip("new"), deleteAfterDeploy: true);
        await PushAsync(setup, "Acme.Busy", "1.0.0", Zip("busy"), deleteAfterDeploy: true);
        await PushAsync(setup, "Acme.Kept", "1.0.0", Zip("kept"), deleteAfterDeploy: false);
        await DeployAsync(setup, "Acme.Busy", "1.0.0", TaskState.Executing);
        await Run<IRepository>(r => r.Database.ExecuteSqlInterpolatedAsync($"UPDATE builtin_package SET published_date = now() - interval '2 days' WHERE feed_id = {setup.FeedId} AND package_id IN ('Acme.Old', 'Acme.Busy', 'Acme.Kept')"));

        await Run<IBuiltInEphemeralPackageService, int>(s => s.ReleaseUnusedAsync(CancellationToken.None));

        (await RowAsync(setup, "Acme.Old", "1.0.0")).BlobDeletedDate.ShouldNotBeNull("pushed two days ago and never deployed");
        (await RowAsync(setup, "Acme.New", "1.0.0")).BlobDeletedDate.ShouldBeNull("still inside the 24 hour grace period");
        (await RowAsync(setup, "Acme.Busy", "1.0.0")).BlobDeletedDate.ShouldBeNull("a running deployment uses it");
        (await RowAsync(setup, "Acme.Kept", "1.0.0")).BlobDeletedDate.ShouldBeNull("kept versions are not ephemeral");
    }

    // === after the file is gone ===

    [Fact]
    public async Task PushingTheSameFileAgain_RestoresTheVersion_AndOtherContentIsRefused()
    {
        var setup = await SetUpAsync();
        var bytes = Zip("app");

        await PushAsync(setup, "Acme.Web", "1.0.0", bytes, deleteAfterDeploy: true);

        var deployed = await DeployAsync(setup, "Acme.Web", "1.0.0", TaskState.Success);

        await ReleaseAfterAsync(deployed.DeploymentId);

        await Should.ThrowAsync<PackageVersionAlreadyExistsException>(() => PushAsync(setup, "Acme.Web", "1.0.0", Zip("other"), deleteAfterDeploy: true));

        var restored = await PushAsync(setup, "Acme.Web", "1.0.0", bytes, deleteAfterDeploy: true);
        var row = await RowAsync(setup, "Acme.Web", "1.0.0");

        restored.Restored.ShouldBeTrue();
        row.BlobDeletedDate.ShouldBeNull();
        (await FileExistsAsync(row)).ShouldBeTrue();
        (await Run<IBuiltInReleasePackageState, List<BuiltInSelectionNoLongerStored>>(s => s.ListNoLongerStoredAsync(deployed.ReleaseId, CancellationToken.None))).ShouldBeEmpty("the release can be deployed again");
    }

    [Fact]
    public async Task ReleaseState_ListsTheSelectionWhoseFileIsGone_AndTheListsCountOnlyStoredFiles()
    {
        var setup = await SetUpAsync();
        var bytes = Zip("app");

        await PushAsync(setup, "Acme.Web", "1.0.0", bytes, deleteAfterDeploy: true);
        await PushAsync(setup, "Acme.Web", "1.0.1", Zip("kept"), deleteAfterDeploy: false);

        var deployed = await DeployAsync(setup, "Acme.Web", "1.0.0", TaskState.Success);

        await ReleaseAfterAsync(deployed.DeploymentId);

        var missing = await Run<IBuiltInReleasePackageState, List<BuiltInSelectionNoLongerStored>>(s => s.ListNoLongerStoredAsync(deployed.ReleaseId, CancellationToken.None));
        var summary = await Run<IBuiltInRepositorySummaryService, GetBuiltInRepositorySummaryResponseData>(s => s.GetAsync(setup.SpaceId, CancellationToken.None));
        var kept = await RowAsync(setup, "Acme.Web", "1.0.1");
        var versions = await Run<IBuiltInPackageQueryService, ListBuiltInPackageVersionsResponseData>(q => q.ListVersionsAsync(new ListBuiltInPackageVersionsRequest { SpaceId = setup.SpaceId, PackageId = "Acme.Web" }, CancellationToken.None));

        missing.Select(m => (m.PackageId, m.Version)).ShouldBe([("Acme.Web", "1.0.0")]);
        summary.VersionCount.ShouldBe(2, "the version row stays");
        summary.TotalSizeBytes.ShouldBe(kept.SizeBytes, "only stored files take space");
        versions.Versions.Single(v => v.Version == "1.0.0").BlobDeletedDate.ShouldNotBeNull();
        versions.Versions.Single(v => v.Version == "1.0.0").UsedByReleaseCount.ShouldBe(1, "the release still selects it");
    }

    [Fact]
    public async Task AStoreHoldingOnlyRemovedFiles_HoldsNoFiles()
    {
        var setup = await SetUpAsync();

        await PushAsync(setup, "Acme.Web", "1.0.0", Zip("app"), deleteAfterDeploy: true);

        var row = await RowAsync(setup, "Acme.Web", "1.0.0");
        var deployed = await DeployAsync(setup, "Acme.Web", "1.0.0", TaskState.Success);

        (await Run<IBuiltInPackageDataProvider, bool>(p => ((IPackageStoreUsage)p).HoldsFilesAsync(row.StoreId, CancellationToken.None))).ShouldBeTrue();

        await ReleaseAfterAsync(deployed.DeploymentId);

        (await Run<IBuiltInPackageDataProvider, bool>(p => ((IPackageStoreUsage)p).HoldsFilesAsync(row.StoreId, CancellationToken.None))).ShouldBeFalse();
    }

    [Fact]
    public async Task DeletingARemovedVersionAReleaseStillSelects_IsRefused_SoTheRowStays()
    {
        var setup = await SetUpAsync();

        await PushAsync(setup, "Acme.Web", "1.0.0", Zip("app"), deleteAfterDeploy: true);

        var deployed = await DeployAsync(setup, "Acme.Web", "1.0.0", TaskState.Success);

        await ReleaseAfterAsync(deployed.DeploymentId);

        await Should.ThrowAsync<PackageVersionInUseException>(() => Run<Squid.Core.Services.Packages.BuiltIn.Retention.IBuiltInPackageDeletionService>(d => d.DeleteVersionAsync(new DeleteBuiltInPackageVersionCommand { SpaceId = setup.SpaceId, PackageId = "Acme.Web", Version = "1.0.0" }, CancellationToken.None)));

        (await RowAsync(setup, "Acme.Web", "1.0.0")).ShouldNotBeNull();
    }
}
