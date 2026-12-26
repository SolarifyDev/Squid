using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DeploymentExecution;
using Squid.Core.Services.DeploymentExecution.Exceptions;
using Squid.Core.Services.DeploymentExecution.Script;
using Squid.Core.Services.Deployments.Deployments;
using Squid.Core.Services.Deployments.Release;
using Squid.Core.Services.Deployments.ServerTask;
using Squid.Core.Services.Packages.BuiltIn.Ephemeral;
using Squid.Core.Services.Packages.BuiltIn.Exceptions;
using Squid.IntegrationTests.Helpers;
using Squid.Message.Models.Deployments.Deployment;
using Squid.Message.Requests.Deployments.Release;
using Shouldly;
using Xunit;

namespace Squid.E2ETests.Deployments.BuiltInPackages;

/// <summary>
/// Ephemeral uploads through the real pipeline (fidelity tier HIGH, as the rest of this class): a package pushed with <c>DeleteAfterDeploy</c> is deployed from the real
/// FileSystem store, and its stored file is removed by the real lifecycle handler when the deployment ends, while the version row, the release, the deployment, its task
/// and its logs all stay and stay readable. A pause keeps the file; pushing the same file again restores it and the same release deploys again.
/// </summary>
public partial class BuiltInFeedDeployE2ETests
{
    private Task<BuiltInPackage> VersionRowAsync(string version) => _fixture.Run<IRepository, BuiltInPackage>(r => r.QueryNoTracking<BuiltInPackage>(p => p.PackageId == PackageId && p.Version == version).SingleAsync());

    private int StoredFileCount() => Directory.Exists(_storeRoot) ? Directory.EnumerateFiles(_storeRoot, "*", SearchOption.AllDirectories).Count() : 0;

    private Task<List<string>> HistoryAsync(int releaseId) => _fixture.Run<IRepository, List<string>>(r => ReleaseHistorySnapshot.TakeAsync(r, releaseId));

    // The release detail endpoint's handler, resolved with the container's real dependencies (this fixture has no HTTP pipeline for the mediator's middleware).
    private async Task<GetReleaseDetailResponse> ReleaseDetailAsync(int releaseId)
    {
        GetReleaseDetailResponse response = null;

        await _fixture.Run<IReleaseDataProvider, IReleaseSelectedPackageDataProvider, IBuiltInReleasePackageState>(async (releases, selections, packages) =>
        {
            var context = new Moq.Mock<Mediator.Net.Context.IReceiveContext<GetReleaseDetailRequest>>();

            context.Setup(c => c.Message).Returns(new GetReleaseDetailRequest { SpaceId = DefaultSpaceId, ReleaseId = releaseId });

            response = await new Squid.Core.Handlers.RequestHandlers.Deployments.Release.GetReleaseDetailRequestHandler(releases, selections, packages).Handle(context.Object, CancellationToken.None);
        });

        return response;
    }

    private async Task<Seeded> PushEphemeralAndSeedAsync(byte[] bytes, string version)
    {
        var feedId = await SeedBuiltInFeedAsync();

        await PushAsync(bytes, $"{PackageId}.{version}.zip", version, deleteAfterDeploy: true);

        return await SeedDeploymentAsync(feedId, version);
    }

    private Task<Seeded> SeedAnotherDeploymentAsync(Seeded of)
    {
        Seeded seeded = null;

        return _fixture.Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) => seeded = await InsertDeploymentAsync(repository, unitOfWork, of)).ContinueWith(_ => seeded);
    }

    [Fact]
    public async Task Ephemeral_SucceededDeployment_GetsThePackage_ThenOnlyTheStoredFileIsRemoved_AndTheHistoryStaysReadable()
    {
        var pushed = BuildPackage();
        var deployment = await PushEphemeralAndSeedAsync(pushed, "2.0.0");

        StoredFileCount().ShouldBe(1);

        await RunPipelineAsync(deployment);

        _fixture.ExecutionCapture.PackageFiles.Values.ShouldContain(bytes => bytes.SequenceEqual(pushed), "the deployment ran with exactly the uploaded file");
        StoredFileCount().ShouldBe(0, "the stored file of an ephemeral upload is removed once its deployment ends; check EphemeralPackageCleanupHandler is registered");

        var row = await VersionRowAsync("2.0.0");

        row.BlobDeletedDate.ShouldNotBeNull("the version row stays, marked as no longer stored");
        row.Sha256.ShouldBe(Hex(pushed));

        await AssertHistoryReadableAsync(deployment, TaskState.Success);
    }

    // The owner's rule: the release, its selected package, the deployment, its task and its logs stay, and the API still serves them.
    private async Task AssertHistoryReadableAsync(Seeded deployment, string taskState)
    {
        await AssertTaskStateAsync(deployment.ServerTaskId, taskState);

        var history = await HistoryAsync(deployment.ReleaseId);

        ReleaseHistorySnapshot.Count(history, "release").ShouldBe(1);
        ReleaseHistorySnapshot.Count(history, "selected").ShouldBe(1);
        ReleaseHistorySnapshot.Count(history, "deployment").ShouldBeGreaterThanOrEqualTo(1);
        ReleaseHistorySnapshot.Count(history, "task").ShouldBeGreaterThanOrEqualTo(1);
        ReleaseHistorySnapshot.Count(history, "activity").ShouldBeGreaterThan(0, "the deployment's activity log must survive");

        var detail = await ReleaseDetailAsync(deployment.ReleaseId);

        detail.Data.Id.ShouldBe(deployment.ReleaseId);
        detail.Data.SelectedPackages.Single().PackageNoLongerStored.ShouldBeTrue("the release says why it cannot be deployed again");
        detail.Data.SelectedPackages.Single().Version.ShouldNotBeNullOrEmpty();

        var tasks = await _fixture.Run<IServerTaskDataProvider, List<ServerTask>>(p => p.GetAllServerTasksAsync(CancellationToken.None));

        tasks.ShouldContain(t => t.Id == deployment.ServerTaskId);
    }

    [Fact]
    public async Task Ephemeral_HistoryIsUnchangedByEverythingThatFollows_TheBackstopAndARestore()
    {
        var pushed = BuildPackage();
        var deployment = await PushEphemeralAndSeedAsync(pushed, "2.1.0");

        await RunPipelineAsync(deployment);

        var before = await HistoryAsync(deployment.ReleaseId);

        await _fixture.Run<IBuiltInEphemeralPackageService, int>(s => s.ReleaseUnusedAsync(CancellationToken.None));
        await PushAsync(pushed, $"{PackageId}.2.1.0.zip", "2.1.0", deleteAfterDeploy: true);

        (await HistoryAsync(deployment.ReleaseId)).ShouldBe(before, "removing and restoring the file never rewrites a release, a deployment, a task or a log");
    }

    [Fact]
    public async Task Ephemeral_FailedDeployment_RemovesTheFile_ThenTheSameFileRestoresIt_AndTheSameReleaseDeploysAgain()
    {
        var pushed = BuildPackage();
        var failed = await PushEphemeralAndSeedAsync(pushed, "2.2.0");

        await Should.ThrowAsync<Squid.Core.Services.DeploymentExecution.Exceptions.DeploymentScriptException>(() => RunAsync(failed, _ => new ScriptExecutionResult { Success = false, ExitCode = 1 }));

        await AssertTaskStateAsync(failed.ServerTaskId, TaskState.Failed);
        StoredFileCount().ShouldBe(0, "a failed deployment ends it too");

        var preview = await _fixture.Run<IDeploymentService, DeploymentPreviewResult>(s => s.PreviewDeploymentAsync(new DeploymentRequestPayload { ReleaseId = failed.ReleaseId, EnvironmentId = failed.EnvironmentId }));

        preview.BlockingReasons.ShouldContain(BuiltInPackageNoLongerStoredException.Describe(PackageId, "2.2.0"), "a new deployment of the release is refused with how to fix it");

        var restored = await PushAsync(pushed, $"{PackageId}.2.2.0.zip", "2.2.0", deleteAfterDeploy: true);

        restored.Restored.ShouldBeTrue();
        (await ReleaseDetailAsync(failed.ReleaseId)).Data.SelectedPackages.Single().PackageNoLongerStored.ShouldBeFalse();

        var retry = await SeedAnotherDeploymentAsync(failed);

        await RunPipelineAsync(retry);

        _fixture.ExecutionCapture.PackageFiles.Values.ShouldContain(bytes => bytes.SequenceEqual(pushed));
        StoredFileCount().ShouldBe(0, "the retry was ephemeral too");
        await AssertTaskStateAsync(failed.ServerTaskId, TaskState.Failed);
    }

    [Fact]
    public async Task Ephemeral_PausedDeployment_KeepsTheFile()
    {
        var deployment = await PushEphemeralAndSeedAsync(BuildPackage(), "2.3.0");

        await RunAsync(deployment, _ => throw new Squid.Core.Halibut.Resilience.AgentUnreachableException("e2e-target", 3));

        await AssertTaskStateAsync(deployment.ServerTaskId, TaskState.Paused);
        StoredFileCount().ShouldBe(1, "a paused deployment acquires its package again when it resumes");
        (await VersionRowAsync("2.3.0")).BlobDeletedDate.ShouldBeNull();

        Directory.Delete(Squid.Core.Services.DeploymentExecution.Packages.PackageAcquisitionServiceExtensions.BuildPackageStoragePath(deployment.DeploymentId), recursive: true);
    }

    [Fact]
    public async Task Ephemeral_TwoDeploymentsOfOneRelease_TheFileStaysUntilTheLastOneEnds()
    {
        var first = await PushEphemeralAndSeedAsync(BuildPackage(), "2.4.0");
        var second = await SeedAnotherDeploymentAsync(first);

        await RunAsync(first, _ => throw new Squid.Core.Halibut.Resilience.AgentUnreachableException("e2e-target", 3));
        await AssertTaskStateAsync(first.ServerTaskId, TaskState.Paused);

        await RunPipelineAsync(second);

        StoredFileCount().ShouldBe(1, "the first deployment is paused and still needs the file");

        await _fixture.Run<IRepository>(r => r.Database.ExecuteSqlInterpolatedAsync($"UPDATE server_task SET state = {TaskState.Cancelled} WHERE id = {first.ServerTaskId}"));
        await _fixture.Run<IBuiltInEphemeralPackageService, int>(s => s.ReleaseAfterDeploymentAsync(first.DeploymentId, CancellationToken.None));

        StoredFileCount().ShouldBe(0, "the last deployment to end releases the file");

        Directory.Delete(Squid.Core.Services.DeploymentExecution.Packages.PackageAcquisitionServiceExtensions.BuildPackageStoragePath(first.DeploymentId), recursive: true);
    }

    // A release whose selection names no package (a variable left unexpanded, an imported release with an empty reference name) shares the version of an
    // ephemeral upload that is still waiting for its own first deployment. That release's deployment fails to acquire anything and ends: the waiting upload's
    // file must stay, since the ended deployment never used it.
    [Fact]
    public async Task Ephemeral_DeploymentOfASelectionNamingNoPackage_EndsWithoutRemovingAnotherUploadOfTheSameVersion()
    {
        var feedId = await SeedBuiltInFeedAsync();

        await PushAsync(BuildPackage(), $"{PackageId}.2.6.0.zip", "2.6.0", deleteAfterDeploy: true);

        var unrelated = await SeedDeploymentAsync(feedId, "2.6.0", packageReferenceName: "#{AppPackage}");

        // The acquisition fetches a built-in package by the selection's reference name, so this deployment can deliver nothing and fails.
        var error = await Should.ThrowAsync<DeploymentAbortedException>(() => RunAsync(unrelated, _ => new ScriptExecutionResult { Success = true, ExitCode = 0 }));
        error.Message.ShouldContain($"The built-in feed {feedId} has no version '2.6.0' of package '#{{AppPackage}}'");
        await AssertTaskStateAsync(unrelated.ServerTaskId, TaskState.Failed);

        StoredFileCount().ShouldBe(1, "the ended deployment used no built-in package, so it must not remove the waiting upload's file; check the scope of BuiltInEphemeralPackageService.ReleaseAfterDeploymentAsync");
        (await VersionRowAsync("2.6.0")).BlobDeletedDate.ShouldBeNull();
    }

    [Fact]
    public async Task KeptUpload_TheDefault_StaysStoredAfterItsDeployment()
    {
        var pushed = BuildPackage();

        await PushAndDeployAsync(pushed, $"{PackageId}.2.5.0.zip", "2.5.0");

        StoredFileCount().ShouldBe(1, "without DeleteAfterDeploy nothing changes: the version is kept");
        (await VersionRowAsync("2.5.0")).BlobDeletedDate.ShouldBeNull();
    }
}
