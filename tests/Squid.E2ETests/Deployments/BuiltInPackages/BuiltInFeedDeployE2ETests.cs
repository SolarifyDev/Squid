using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Deployments.Account;
using Squid.Core.Services.DeploymentExecution;
using Squid.Core.Services.DeploymentExecution.Packages;
using Squid.Core.Services.DeploymentExecution.Script;
using Squid.Core.Services.Deployments.ServerTask;
using Squid.Core.Services.Packages.BuiltIn;
using Squid.Core.Services.Packages.BuiltIn.Exceptions;
using Squid.Core.Services.Packages.Storage;
using Squid.E2ETests.Infrastructure;
using Squid.IntegrationTests.Helpers;
using Squid.Message.Commands.BuiltInPackages;
using Squid.Message.Commands.PackageStorage;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Account;
using Shouldly;
using Xunit;
using Environment = Squid.Core.Persistence.Entities.Deployments.Environment;

namespace Squid.E2ETests.Deployments.BuiltInPackages;

/// <summary>
/// Fidelity tier: HIGH for everything between the upload and the acquired file. A package is pushed through the real push service into the real FileSystem
/// package store and the real Postgres index; a release selects it from the built-in feed; the real deployment pipeline (<c>DeploymentTaskExecutor.ProcessAsync</c>,
/// the real acquisition phase, the real router and the real built-in source) fetches it. Only the last hop is captured, as in every Pattern 2 test: the script
/// the target would run goes to <see cref="CapturingExecutionStrategy"/> instead of a cluster, so the test needs no Kind or Tentacle. The assertion is on the
/// bytes of the file the deployment acquired, compared with the bytes that were pushed.
/// </summary>
[Trait("Category", "E2E")]
[Collection(Squid.E2ETests.Deployments.Publishing.PublishCollections.Pipeline)]
public partial class BuiltInFeedDeployE2ETests : IClassFixture<Deployments.DeploymentPipelineFixture<BuiltInFeedDeployE2ETests>>, IDisposable
{
    private const int DefaultSpaceId = 1;
    private const string ActionName = "Run packaged script";
    private const string PackageId = "Acme.Web";

    private readonly Deployments.DeploymentPipelineFixture<BuiltInFeedDeployE2ETests> _fixture;
    private readonly string _storeRoot = Path.Combine(Path.GetTempPath(), $"squid-e2e-builtin-{Guid.NewGuid():N}");

    public BuiltInFeedDeployE2ETests(Deployments.DeploymentPipelineFixture<BuiltInFeedDeployE2ETests> fixture)
    {
        _fixture = fixture;
    }

    public void Dispose()
    {
        if (Directory.Exists(_storeRoot)) Directory.Delete(_storeRoot, recursive: true);
    }

    private static byte[] BuildPackage(string script = null)
    {
        using var buffer = new MemoryStream();

        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, content) in new[] { ("app/values.yaml", "greeting: hello from the built-in feed"), ("app/bin/app.dll", "binary") })
            {
                using var writer = new StreamWriter(zip.CreateEntry(name).Open(), new UTF8Encoding(false));

                writer.Write(content);
            }

            if (script != null)
            {
                using var writer = new StreamWriter(zip.CreateEntry("scripts/deploy.sh").Open(), new UTF8Encoding(false));
                writer.Write(script);
            }
        }

        return buffer.ToArray();
    }

    [Fact]
    public async Task PushedPackage_SelectedByARelease_IsDeliveredToTheDeploymentFromTheBuiltInFeed()
    {
        var pushed = BuildPackage();

        var deployed = await PushAndDeployAsync(pushed, $"{PackageId}.1.0.7.zip", "1.0.7");

        _fixture.ExecutionCapture.PackageFiles.ShouldContainKey(deployed.Acquired, $"the deployment should have acquired the pushed package at {deployed.Acquired}");
        _fixture.ExecutionCapture.PackageFiles[deployed.Acquired].ShouldBe(pushed, "the acquired file must be exactly the bytes that were pushed");

        // The release now relies on that version, so the feed refuses to overwrite it.
        await Should.ThrowAsync<PackageVersionInUseException>(() => PushAsync(BuildPackageVariant(), $"{PackageId}.1.0.7.zip", version: "1.0.7", replace: true));
    }

    [Fact]
    public async Task PackageSourcedScript_AcquiresSelectedVersionBeforePreparingAndRunningScript()
    {
        const string script = "printf 'package-result=%d' $((6 * 7))";
        var feedId = await SeedBuiltInFeedAsync();
        await PushAsync(BuildPackage(script), $"{PackageId}.1.3.0.zip", "1.3.0");
        await PushAsync(BuildPackage("exit 1"), $"{PackageId}.1.3.1.zip", "1.3.1");
        var seeded = await SeedDeploymentAsync(feedId, "1.3.0", scriptFromPackage: true);

        // The fixture normally stops at dispatch. Run the server request here so success also depends on its output.
        string output = null;
        await RunAsync(seeded, request =>
        {
            request.ScriptBody.ShouldBe(script);
            using var process = Process.Start(new ProcessStartInfo("bash")
            {
                UseShellExecute = false, RedirectStandardOutput = true,
                ArgumentList = { "--noprofile", "--norc", "-c", request.ScriptBody }
            });
            output = process.StandardOutput.ReadToEnd();
            process.WaitForExit();
            return new ScriptExecutionResult { Success = process.ExitCode == 0, ExitCode = process.ExitCode };
        });

        await AssertTaskStateAsync(seeded.ServerTaskId, TaskState.Success);
        _fixture.ExecutionCapture.CapturedRequests.ShouldHaveSingleItem();
        output.ShouldBe("package-result=42");
    }

    [Fact]
    public async Task PushedTarGz_KeepsItsRealExtension_AndIsDeliveredByteForByte()
    {
        var pushed = BuildTarGz();

        var deployed = await PushAndDeployAsync(pushed, $"{PackageId}.1.0.8.tar.gz", "1.0.8");

        deployed.Acquired.ShouldEndWith($"{PackageId}.1.0.8.tar.gz");
        _fixture.ExecutionCapture.PackageFiles[deployed.Acquired].ShouldBe(pushed);
    }

    [Fact]
    public async Task ReplacedVersion_IsDeliveredWithTheReplacementsBytes_NotTheOriginals()
    {
        var feedId = await SeedBuiltInFeedAsync();
        var original = BuildPackage();
        var replacement = BuildPackageVariant();

        await PushAsync(original, $"{PackageId}.1.0.9.zip", version: "1.0.9");
        await PushAsync(replacement, $"{PackageId}.1.0.9.zip", version: "1.0.9", replace: true);

        var serverTask = await SeedDeploymentAsync(feedId, "1.0.9");

        await RunPipelineAsync(serverTask);

        var acquired = Path.Combine(PackageAcquisitionServiceExtensions.BuildPackageStoragePath(serverTask.DeploymentId), Hex(replacement), $"{PackageId}.1.0.9.zip");

        _fixture.ExecutionCapture.PackageFiles[acquired].ShouldBe(replacement);
        _fixture.ExecutionCapture.PackageFiles.Keys.ShouldNotContain(k => k.Contains(Hex(original)), "the original bytes must never reach the deployment");
    }

    // === the server's working copy of an acquired package ===

    [Fact]
    public async Task SucceededDeployment_RemovesItsAcquiredCopy_AndKeepsTheStoredPackage()
    {
        var pushed = BuildPackage();

        var deployed = await PushAndDeployAsync(pushed, $"{PackageId}.1.1.0.zip", "1.1.0");

        _fixture.ExecutionCapture.PackageFiles.ShouldContainKey(deployed.Acquired, "the copy existed while the step ran");
        Directory.Exists(PackageAcquisitionServiceExtensions.BuildPackageStoragePath(deployed.DeploymentId)).ShouldBeFalse($"the copy under {PackageAcquisitionServiceExtensions.BuildPackageStoragePath(deployed.DeploymentId)} must be removed once the deployment ends; check AcquiredPackageCleanupHandler is registered");
        Directory.EnumerateFiles(_storeRoot, "*", SearchOption.AllDirectories).ShouldNotBeEmpty("only the working copy goes: the stored package stays in the feed's store");
    }

    [Fact]
    public async Task FailedDeployment_RemovesItsAcquiredCopy()
    {
        var feedId = await SeedBuiltInFeedAsync();

        await PushAsync(BuildPackage(), $"{PackageId}.1.1.1.zip", "1.1.1");

        var serverTask = await SeedDeploymentAsync(feedId, "1.1.1");

        await Should.ThrowAsync<Squid.Core.Services.DeploymentExecution.Exceptions.DeploymentScriptException>(() => RunAsync(serverTask, _ => new ScriptExecutionResult { Success = false, ExitCode = 1 }));

        await AssertTaskStateAsync(serverTask.ServerTaskId, TaskState.Failed);
        _fixture.ExecutionCapture.PackageFiles.ShouldNotBeEmpty("the package was acquired before the step failed");
        Directory.Exists(PackageAcquisitionServiceExtensions.BuildPackageStoragePath(serverTask.DeploymentId)).ShouldBeFalse("a failed deployment's copy must be removed too");
    }

    [Fact]
    public async Task PausedDeployment_KeepsItsAcquiredCopy_ForTheResume()
    {
        var feedId = await SeedBuiltInFeedAsync();

        await PushAsync(BuildPackage(), $"{PackageId}.1.1.2.zip", "1.1.2");

        var serverTask = await SeedDeploymentAsync(feedId, "1.1.2");

        await RunAsync(serverTask, _ => throw new Squid.Core.Halibut.Resilience.AgentUnreachableException("e2e-target", 3));

        await AssertTaskStateAsync(serverTask.ServerTaskId, TaskState.Paused);
        Directory.Exists(PackageAcquisitionServiceExtensions.BuildPackageStoragePath(serverTask.DeploymentId)).ShouldBeTrue("a paused deployment may resume and still need its copy");

        Directory.Delete(PackageAcquisitionServiceExtensions.BuildPackageStoragePath(serverTask.DeploymentId), recursive: true);
    }

    [Fact]
    public async Task ResumedDeployment_PausedAfterItsPackagesWereAcquired_StillGetsThePackage()
    {
        var pushed = BuildPackage();
        var feedId = await SeedBuiltInFeedAsync();

        await PushAsync(pushed, $"{PackageId}.1.2.0.zip", "1.2.0");

        var serverTask = await SeedDeploymentAsync(feedId, "1.2.0");

        // First run: the package is acquired (its batch completes and is checkpointed), then the step's agent is unreachable and the deployment pauses.
        await RunAsync(serverTask, _ => throw new Squid.Core.Halibut.Resilience.AgentUnreachableException("e2e-target", 3));
        await AssertTaskStateAsync(serverTask.ServerTaskId, TaskState.Paused);

        // The resume skips the completed acquisition batch; the step that uses the package must still be handed it.
        await RunAsync(serverTask, _ => new ScriptExecutionResult { Success = true, ExitCode = 0 }, resume: true);
        await AssertTaskStateAsync(serverTask.ServerTaskId, TaskState.Success);

        var resumed = _fixture.ExecutionCapture.CapturedRequests.Single(r => r.ScriptBody.Contains("built-in-feed-e2e-marker"));

        resumed.PackageReferences.ShouldNotBeEmpty("the resumed step ran without its package: the acquisition batch was skipped on resume and nothing re-acquired it");
        _fixture.ExecutionCapture.PackageFiles[resumed.PackageReferences.Single().LocalPath].ShouldBe(pushed);
    }

    private async Task RunAsync(Seeded serverTask, Func<ScriptExecutionRequest, ScriptExecutionResult> result, bool resume = false)
    {
        _fixture.ExecutionCapture.Clear();
        _fixture.ExecutionCapture.ResultFactory = result;

        await _fixture.Run<IDeploymentTaskExecutor>(executor => executor.ProcessAsync(serverTask.ServerTaskId, CancellationToken.None, resume));
    }

    private sealed record Deployed(string Acquired, int DeploymentId);

    private async Task<Deployed> PushAndDeployAsync(byte[] pushed, string fileName, string version)
    {
        var feedId = await SeedBuiltInFeedAsync();

        await PushAsync(pushed, fileName, version);

        var serverTask = await SeedDeploymentAsync(feedId, version);

        await RunPipelineAsync(serverTask);

        var extension = fileName.EndsWith(".tar.gz", StringComparison.Ordinal) ? ".tar.gz" : ".zip";

        return new Deployed(Path.Combine(PackageAcquisitionServiceExtensions.BuildPackageStoragePath(serverTask.DeploymentId), Hex(pushed), $"{PackageId}.{version}{extension}"), serverTask.DeploymentId);
    }

    private async Task RunPipelineAsync(Seeded serverTask)
    {
        _fixture.ExecutionCapture.Clear();

        await _fixture.Run<IDeploymentTaskExecutor>(executor => executor.ProcessAsync(serverTask.ServerTaskId, CancellationToken.None));

        await AssertTaskStateAsync(serverTask.ServerTaskId, TaskState.Success);

        _fixture.ExecutionCapture.CapturedRequests.ShouldContain(r => r.ScriptBody.Contains("built-in-feed-e2e-marker"), "the step that uses the package ran after it was acquired");
    }

    private static byte[] BuildTarGz()
    {
        using var buffer = new MemoryStream();

        using (var gzip = new System.IO.Compression.GZipStream(buffer, System.IO.Compression.CompressionLevel.Fastest, leaveOpen: true))
        using (var tar = new System.Formats.Tar.TarWriter(gzip, System.Formats.Tar.TarEntryFormat.Pax, leaveOpen: false))
        {
            foreach (var (name, content) in new[] { ("./values.yaml", "greeting: hello from a tarball"), ("./bin/app.dll", "binary") })
                tar.WriteEntry(new System.Formats.Tar.PaxTarEntry(System.Formats.Tar.TarEntryType.RegularFile, name) { DataStream = new MemoryStream(Encoding.UTF8.GetBytes(content)) });
        }

        return buffer.ToArray();
    }

    private static byte[] BuildPackageVariant()
    {
        using var buffer = new MemoryStream();

        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            using var writer = new StreamWriter(zip.CreateEntry("app/values.yaml").Open(), new UTF8Encoding(false));

            writer.Write("greeting: changed");
        }

        return buffer.ToArray();
    }

    private static string Hex(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private async Task<int> SeedBuiltInFeedAsync()
    {
        var storeId = await _fixture.Run<IPackageStoreService, int>(async s =>
        {
            var store = await s.CreateAsync(new CreatePackageStoreCommand { Name = $"E2E {Guid.NewGuid():N}"[..20], Kind = "FileSystem", Properties = new Dictionary<string, string> { ["Root"] = _storeRoot } }, CancellationToken.None);

            await s.SetDefaultAsync(store.Id, CancellationToken.None);

            return store.Id;
        });

        storeId.ShouldBeGreaterThan(0);

        await _fixture.Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            if (await repository.GetByIdAsync<Space>(DefaultSpaceId) != null) return;

            await repository.InsertAsync(new Space { Id = DefaultSpaceId, Name = "Default", Slug = "default", Json = "{}" });
            await unitOfWork.SaveChangesAsync();
        });

        await _fixture.Run<IBuiltInFeedProvisioner>(p => p.EnsureAsync(DefaultSpaceId, CancellationToken.None));

        return (await _fixture.Run<IBuiltInFeedLocator, ExternalFeed>(l => l.GetAsync(DefaultSpaceId, CancellationToken.None))).Id;
    }

    private Task<PushBuiltInPackageResponseData> PushAsync(byte[] bytes, string fileName, string version, bool replace = false, bool deleteAfterDeploy = false)
    {
        var command = new PushBuiltInPackageCommand { SpaceId = DefaultSpaceId, FileName = fileName, Version = version, Replace = replace, DeleteAfterDeploy = deleteAfterDeploy, Content = new MemoryStream(bytes), DeclaredSizeBytes = bytes.Length };

        return _fixture.Run<IBuiltInPackagePushService, PushBuiltInPackageResponseData>(push => push.PushAsync(command, CancellationToken.None));
    }

    private sealed record Seeded(int ServerTaskId, int DeploymentId, int ReleaseId = 0, int ProjectId = 0, int ChannelId = 0, int EnvironmentId = 0);

    private async Task<Seeded> SeedDeploymentAsync(int builtInFeedId, string packageVersion, string packageReferenceName = PackageId, bool scriptFromPackage = false)
    {
        Seeded seeded = null;

        await _fixture.Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            var builder = new TestDataBuilder(repository, unitOfWork);

            var variableSet = await builder.CreateVariableSetAsync();
            var project = await builder.CreateProjectAsync(variableSet.Id);
            await builder.UpdateVariableSetOwnerAsync(variableSet, project.Id);

            var process = await builder.CreateDeploymentProcessAsync();
            await builder.UpdateProjectProcessIdAsync(project, process.Id);

            var step = await builder.CreateDeploymentStepAsync(process.Id, 1, "Use the package", "Action", "Success");
            var action = await builder.CreateDeploymentActionAsync(step.Id, 1, ActionName, actionType: "Squid.Script");

            if (scriptFromPackage)
            {
                await builder.CreateStepPropertiesAsync(step.Id, ("Squid.Action.RunOnServer", "true"));
                await builder.CreateActionPropertiesAsync(action.Id,
                    ("Squid.Action.Script.ScriptSource", "Package"), ("Squid.Action.Script.Syntax", "Bash"),
                    ("Squid.Action.Script.ScriptFileName", "scripts/deploy.sh"),
                    ("Squid.Action.Package.FeedId", builtInFeedId.ToString()), ("Squid.Action.Package.PackageId", PackageId));
            }
            else
            {
                await builder.CreateStepPropertiesAsync(step.Id, ("Squid.Action.TargetRoles", "k8s"));
                await builder.CreateActionMachineRolesAsync(action.Id, "k8s");
                await builder.CreateActionPropertiesAsync(action.Id, ("Squid.Action.Script.ScriptBody", "echo 'built-in-feed-e2e-marker'"), ("Squid.Action.Script.Syntax", "Bash"));
            }

            var channel = await builder.CreateChannelAsync(project.Id, project.LifecycleId);
            var environment = await builder.CreateEnvironmentAsync($"E2E BuiltIn Env {Guid.NewGuid().ToString("N")[..6]}");

            if (!scriptFromPackage) await InsertMachineAsync(repository, unitOfWork, environment);

            var release = await builder.CreateReleaseAsync(project.Id, channel.Id, "1.0.0");

            await repository.InsertAsync(new ReleaseSelectedPackage { ReleaseId = release.Id, FeedId = builtInFeedId, ActionName = ActionName, PackageReferenceName = packageReferenceName, Version = packageVersion });
            await unitOfWork.SaveChangesAsync();

            seeded = await InsertDeploymentAsync(repository, unitOfWork, new Seeded(0, 0, release.Id, project.Id, channel.Id, environment.Id));
        });

        return seeded;
    }

    // A deployment of the release and its pending server task, as the deployment service would create them.
    private static async Task<Seeded> InsertDeploymentAsync(IRepository repository, IUnitOfWork unitOfWork, Seeded of)
    {
        var deployment = new Deployment
        {
            Name = $"E2E BuiltIn Deployment {Guid.NewGuid().ToString("N")[..6]}",
            SpaceId = DefaultSpaceId,
            ChannelId = of.ChannelId,
            ProjectId = of.ProjectId,
            ReleaseId = of.ReleaseId,
            EnvironmentId = of.EnvironmentId,
            DeployedBy = 1,
            CreatedDate = DateTimeOffset.UtcNow,
            Json = string.Empty
        };

        await repository.InsertAsync(deployment);
        await unitOfWork.SaveChangesAsync();

        var serverTask = NewServerTask(of.ProjectId, of.EnvironmentId);

        await repository.InsertAsync(serverTask);
        await unitOfWork.SaveChangesAsync();

        deployment.TaskId = serverTask.Id;
        await repository.UpdateAsync(deployment);
        await unitOfWork.SaveChangesAsync();

        return of with { ServerTaskId = serverTask.Id, DeploymentId = deployment.Id };
    }

    private static async Task InsertMachineAsync(IRepository repository, IUnitOfWork unitOfWork, Environment environment)
    {
        var endpointJson = JsonSerializer.Serialize(new
        {
            CommunicationStyle = "KubernetesApi",
            ClusterUrl = "https://localhost:6443",
            SkipTlsVerification = "True",
            Namespace = "default",
            ResourceReferences = new[] { new { Type = (int)EndpointResourceType.AuthenticationAccount, ResourceId = 1 } }
        });

        await repository.InsertAsync(new Machine { Name = $"E2E BuiltIn Target {Guid.NewGuid().ToString("N")[..6]}", IsDisabled = false, Roles = "k8s", EnvironmentIds = environment.Id.ToString(), Endpoint = endpointJson, SpaceId = DefaultSpaceId, Slug = $"e2e-builtin-target-{Guid.NewGuid().ToString("N")[..6]}" });
        await repository.InsertAsync(new DeploymentAccount
        {
            SpaceId = DefaultSpaceId,
            Name = $"E2E BuiltIn Account {Guid.NewGuid().ToString("N")[..6]}",
            Slug = $"e2e-builtin-account-{Guid.NewGuid().ToString("N")[..6]}",
            AccountType = AccountType.Token,
            Credentials = DeploymentAccountCredentialsConverter.Serialize(new TokenCredentials { Token = "e2e-test-token" })
        });
        await unitOfWork.SaveChangesAsync();
    }

    private static ServerTask NewServerTask(int projectId, int environmentId)
    {
        return new ServerTask
        {
            Name = $"E2E BuiltIn Task {Guid.NewGuid().ToString("N")[..6]}",
            Description = "E2E built-in feed test",
            QueueTime = DateTimeOffset.UtcNow,
            State = TaskState.Pending,
            ServerTaskType = "Deploy",
            ProjectId = projectId,
            EnvironmentId = environmentId,
            SpaceId = DefaultSpaceId,
            LastModifiedDate = DateTimeOffset.UtcNow,
            BusinessProcessState = "Queued",
            StateOrder = 1,
            Weight = 1,
            BatchId = 0,
            JSON = string.Empty,
            HasWarningsOrErrors = false,
            ServerNodeId = Guid.NewGuid(),
            DurationSeconds = 0,
            DataVersion = Array.Empty<byte>()
        };
    }

    private async Task AssertTaskStateAsync(int serverTaskId, string expectedState)
    {
        await _fixture.Run<IServerTaskDataProvider>(async provider =>
        {
            var tasks = await provider.GetAllServerTasksAsync(CancellationToken.None);

            tasks.Single(t => t.Id == serverTaskId).State.ShouldBe(expectedState);
        });
    }
}
