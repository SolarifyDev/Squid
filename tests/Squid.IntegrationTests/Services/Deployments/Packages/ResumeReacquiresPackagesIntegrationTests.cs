using System.Security.Cryptography;
using System.Text;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DeploymentExecution;
using Squid.Core.Services.DeploymentExecution.Lifecycle;
using Squid.Core.Services.DeploymentExecution.Packages;
using Squid.Core.Services.DeploymentExecution.Pipeline;
using Squid.Core.Services.DeploymentExecution.Pipeline.Phases;
using Squid.Core.Services.Deployments.Checkpoints;
using Squid.Core.Services.Deployments.ServerTask;
using Squid.Core.Services.Packages.BuiltIn;
using Squid.Core.Services.Packages.Storage;
using Squid.IntegrationTests.Helpers;
using Squid.Message.Commands.BuiltInPackages;
using Squid.Message.Commands.PackageStorage;
using Squid.Message.Models.Deployments.Process;
using Squid.Message.Models.Deployments.Variable;
using Squid.Message.Models.PackageStorage;

namespace Squid.IntegrationTests.Services.Deployments.Packages;

/// <summary>
/// Integration tier on the real Postgres schema, the real checkpoint service and the real built-in feed + FileSystem store: a checkpoint saying the acquisition batch
/// completed is read back by the real resume phase, and the real step phase must acquire the package again, because acquired packages only live in a run's context.
/// </summary>
public class ResumeReacquiresPackagesIntegrationTests : IntegrationTestBase<ResumeReacquiresPackagesIntegrationTests>, IDisposable
{
    private const string ActionName = "Deploy";
    private const string PackageId = "Acme.Web";

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"squid-it-resume-{Guid.NewGuid():N}");
    private int _deploymentId;

    public ResumeReacquiresPackagesIntegrationTests() : base("ResumeReacquiresPackages", "squid_it_resume_reacquires_packages")
    {
    }

    void IDisposable.Dispose()
    {
        Dispose();

        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);

        var acquired = PackageAcquisitionServiceExtensions.BuildPackageStoragePath(_deploymentId);

        if (_deploymentId > 0 && Directory.Exists(acquired)) Directory.Delete(acquired, recursive: true);
    }

    private static byte[] Zip()
    {
        using var buffer = new MemoryStream();

        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        using (var writer = new StreamWriter(zip.CreateEntry("index.html").Open(), new UTF8Encoding(false)))
            writer.Write($"resume {Guid.NewGuid():N}");

        return buffer.ToArray();
    }

    private async Task<int> SeedFeedWithPackageAsync(byte[] bytes)
    {
        var store = await Run<IPackageStoreService, PackageStoreDto>(s => s.CreateAsync(new CreatePackageStoreCommand { Name = $"Disk {Guid.NewGuid():N}", Kind = "FileSystem", Properties = new Dictionary<string, string> { ["Root"] = _root } }, CancellationToken.None));

        await Run<IPackageStoreService, PackageStoreDto>(s => s.SetDefaultAsync(store.Id, CancellationToken.None));

        var spaceId = 0;

        await Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            var slug = $"s{Guid.NewGuid():N}"[..12];
            var space = new Space { Name = slug, Slug = slug, Json = "{}" };

            await repository.InsertAsync(space);
            await unitOfWork.SaveChangesAsync();

            spaceId = space.Id;
        });

        await Run<IBuiltInFeedProvisioner>(p => p.EnsureAsync(spaceId, CancellationToken.None));
        await Run<IBuiltInPackagePushService, PushBuiltInPackageResponseData>(p => p.PushAsync(new PushBuiltInPackageCommand { SpaceId = spaceId, FileName = "package.zip", PackageId = PackageId, Version = "1.0.0", Content = new MemoryStream(bytes), DeclaredSizeBytes = bytes.Length }, CancellationToken.None));

        return (await Run<IBuiltInFeedLocator, ExternalFeed>(l => l.GetAsync(spaceId, CancellationToken.None))).Id;
    }

    private async Task<(int TaskId, int DeploymentId)> SeedPausedDeploymentAsync(int completedBatchIndex)
    {
        (int, int) seeded = default;

        await Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            var builder = new TestDataBuilder(repository, unitOfWork);
            var task = await builder.CreateServerTaskAsync(TaskState.Paused);
            var deployment = await builder.CreateDeploymentAsync(projectId: 1, environmentId: 1, releaseId: 1, taskId: task.Id);

            seeded = (task.Id, deployment.Id);
        });

        await Run<IDeploymentCheckpointService>(c => c.SaveAsync(new DeploymentExecutionCheckpoint { ServerTaskId = seeded.Item1, DeploymentId = seeded.Item2, LastCompletedBatchIndex = completedBatchIndex, BatchStatesJson = "{}" }, CancellationToken.None));

        return seeded;
    }

    private static DeploymentStepDto AcquisitionStep() => new() { Id = -1, StepOrder = 1, Name = "Acquire Packages", StepType = "AcquirePackages", Condition = "Success", StartTrigger = "StartAfterPrevious", IsRequired = true, Actions = [] };

    // The resume phase and the step phase as the pipeline runs them, in one scope with the lifecycle initialised for this context.
    private Task RunResumeAndStepsAsync(DeploymentTaskContext ctx)
    {
        return Run<IDeploymentLifecycle, IEnumerable<IDeploymentPipelinePhase>>(async (lifecycle, phases) =>
        {
            var ordered = phases.ToList();

            lifecycle.Initialize(ctx);

            await ordered.OfType<ResumeCheckpointPhase>().Single().ExecuteAsync(ctx, CancellationToken.None);
            await ordered.OfType<ExecuteStepsPhase>().Single().ExecuteAsync(ctx, CancellationToken.None);
        });
    }

    [Fact]
    public async Task Resume_AfterTheCheckpointedAcquisitionBatch_AcquiresThePackageAgainFromTheStore()
    {
        var bytes = Zip();
        var feedId = await SeedFeedWithPackageAsync(bytes);
        var (taskId, deploymentId) = await SeedPausedDeploymentAsync(completedBatchIndex: 0);

        _deploymentId = deploymentId;

        var ctx = new DeploymentTaskContext
        {
            ServerTaskId = taskId,
            Deployment = new Deployment { Id = deploymentId, TaskId = taskId },
            Steps = [AcquisitionStep()],
            SelectedPackages = [new ReleaseSelectedPackage { ReleaseId = 1, FeedId = feedId, ActionName = ActionName, PackageReferenceName = PackageId, Version = "1.0.0" }],
            Variables = new List<VariableDto>()
        };

        await RunResumeAndStepsAsync(ctx);

        ctx.ResumeFromBatchIndex.ShouldBe(0, "the real checkpoint says the acquisition batch completed");
        ctx.AcquiredPackages.ShouldContainKey(PackageId, "a resumed run that skips the acquisition batch must still acquire the package for the steps after it");
        (await File.ReadAllBytesAsync(ctx.AcquiredPackages[PackageId].LocalPath)).ShouldBe(bytes);
        ctx.AcquiredPackages[PackageId].Hash.ShouldBe(Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant());
    }
}
