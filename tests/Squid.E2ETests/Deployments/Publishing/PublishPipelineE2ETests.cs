using System.IO.Compression;
using System.Text;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DeploymentExecution;
using Squid.Core.Services.DeploymentExecution.Exceptions;
using Squid.Core.Services.DeploymentExecution.Filtering;
using Squid.Core.Services.DeploymentExecution.Packages;
using Squid.Core.Services.DeploymentExecution.Script;
using Squid.Core.Services.Common;
using Squid.Core.Services.Deployments.Rollback;
using Squid.Core.Services.Deployments.ServerTask;
using Squid.Core.Services.Packages.BuiltIn;
using Squid.Core.Services.Packages.Storage;
using Squid.Core.Services.Publishing;
using Squid.Core.Services.Publishing.Outcomes;
using Squid.Core.Services.Publishing.Recipes.StaticSite;
using Squid.Message.Commands.BuiltInPackages;
using Squid.Message.Commands.Deployments.Deployment;
using Squid.Message.Commands.PackageStorage;
using Squid.Message.Commands.Publishing;
using Squid.Message.Constants;
using Squid.Message.Enums;
using Squid.Message.Enums.Deployments;
using Squid.Message.Models.Deployments.Execution;
using Squid.Message.Models.Deployments.Snapshots;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;
using Environment = Squid.Core.Persistence.Entities.Deployments.Environment;

namespace Squid.E2ETests.Deployments.Publishing;

/// <summary>
/// Fidelity tier: MEDIUM-MOCK. Everything up to the target is real: a package pushed through the real push service, published as an app through the real publish service
/// (recipe, project, process, variables, release, deployment), and the queued deployment run by the real <c>DeploymentTaskExecutor</c> with real acquisition from the
/// built-in feed, real variable substitution and the real Tentacle renderer. But the Tentacle itself is a mock: the capturing strategy answers the deploy-package step with
/// the <c>setVariable</c> line Calamari would print and executes nothing, so what the test asserts is the exact script the target would have received, not that it runs
/// (the Docker E2E tests run such scripts against a real Docker daemon).
/// </summary>
[Trait("Category", "E2E")]
[Collection(PublishCollections.Pipeline)]
public class PublishPipelineE2ETests : IClassFixture<DeploymentPipelineFixture<PublishPipelineE2ETests>>, IDisposable
{
    private const string Role = "web";
    private const string InstallDir = "/opt/squid/apps/acme-web/1.2.3";

    private readonly DeploymentPipelineFixture<PublishPipelineE2ETests> _fixture;
    private readonly string _storeRoot = Path.Combine(Path.GetTempPath(), $"squid-e2e-publish-pipeline-{Guid.NewGuid():N}");

    public PublishPipelineE2ETests(DeploymentPipelineFixture<PublishPipelineE2ETests> fixture)
    {
        _fixture = fixture;
    }

    public void Dispose()
    {
        if (Directory.Exists(_storeRoot)) Directory.Delete(_storeRoot, recursive: true);
    }

    private static byte[] Zip(params (string Name, string Content)[] entries)
    {
        using var buffer = new MemoryStream();

        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, content) in entries)
            {
                using var writer = new StreamWriter(zip.CreateEntry(name).Open(), new UTF8Encoding(false));

                writer.Write(content);
            }
        }

        return buffer.ToArray();
    }

    [Fact]
    public async Task StaticSite_TheTargetReceivesTheExtractionStepThenTheServeScript_WithTheFolderFilledIn()
    {
        var published = await PublishAsync(Zip(("site/dist/index.html", "<h1>hi</h1>")), hostPort: 8088);

        var requests = await RunAsync(published);

        requests.Count.ShouldBe(2, "one request per step: extract the package, then serve it");
        requests[0].CalamariCommand.ShouldBe("deploy-package");
        requests[0].PackageReferences.Single().PackageId.ShouldBe("Acme.Web");

        var script = requests[1].ScriptBody;

        Decoded(script, "the folder the package was extracted into").ShouldBe(InstallDir);
        Decoded(script, "the host port").ShouldBe("8088");
        Decoded(script, "the project id").ShouldBe(published.Data.ProjectId.ToString());
        script.ShouldNotContain(InstallDir, Case.Sensitive, "a deployment value reaches the script only as Base64");
        script.ShouldContain("SITE_SUB_PATH='site/dist'");
        script.ShouldContain("SERVER_IMAGE='caddy:2.11.9'");
        script.ShouldContain("HEALTH_PATH='/'");
        script.ShouldNotContain("#{", Case.Sensitive, "every variable must be substituted before the script reaches the target");
        requests[1].Syntax.ShouldBe(ScriptSyntax.Bash);
    }

    [Fact]
    public async Task DockerfileApp_TheTargetReceivesTheBuildScript_WithTheReleaseNumberAndThePort()
    {
        var published = await PublishAsync(Zip(("app/Dockerfile", "FROM busybox\nEXPOSE 3000\n"), ("app/squid.yaml", "health:\n  path: /healthz\n")), hostPort: 8089);

        published.Data.RecipeKind.ShouldBe("dockerfile");

        var requests = await RunAsync(published);
        var script = requests[1].ScriptBody;

        Decoded(script, "the folder the package was extracted into").ShouldBe(InstallDir);
        Decoded(script, "the host port").ShouldBe("8089");
        Decoded(script, "the release number").ShouldBe("1.2.3");
        script.ShouldContain("BUILD_SUB_PATH='app'");
        script.ShouldContain("CONTAINER_PORT=3000");
        script.ShouldContain("HEALTH_PATH='/healthz'");
        script.ShouldNotContain("#{");
    }

    [Theory]
    [InlineData(true, "publishResult port=\"ODA4OA==\" host=\"MTAuMC4wLjU=\"", 8088, null)]
    [InlineData(false, "publishFailure code=\"cG9ydF9taXNtYXRjaA==\" detail=\"MzAwMA==\"", null, "port_mismatch")]
    public async Task WhatTheScriptReports_IsKeptWithTheTask_WhetherItSucceedsOrFails(bool succeeds, string report, int? port, string failure)
    {
        var published = await PublishAsync(Zip(("index.html", "<h1>hi</h1>")), hostPort: 8088);

        await RunAsync(published, new ScriptExecutionResult { Success = succeeds, ExitCode = succeeds ? 0 : 1, LogLines = [$"##squid[{report}]"] }, succeeds ? TaskState.Success : TaskState.Failed);

        await _fixture.Run<IServerTaskDataProvider>(async provider =>
        {
            var task = (await provider.GetAllServerTasksAsync(CancellationToken.None)).Single(t => t.Id == published.Data.TaskId);
            var outcome = PublishOutcomeJson.Read(task.JSON).ShouldHaveSingleItem("the task's final state must not have overwritten the outcome recorded before it");

            outcome.MachineId.ShouldBeGreaterThan(0);
            outcome.Port.ShouldBe(port);
            outcome.FailureCode.ShouldBe(failure);
        });
    }

    // The first deployment, the same version published again and a rollback: whatever deploys the release, the site is served as a new version is, and the release keeps its script.
    [Fact]
    public async Task AReleaseOfAnEarlierSquid_ServesItsSiteAsANewVersionDoes_HoweverItIsDeployed()
    {
        var published = await PublishAsync(Zip(("index.html", "<h1>hi</h1>")), hostPort: 8088);
        var stored = await StoreScriptOfReleaseAsync(published.Data.ReleaseId, ReleasedSiteScripts.Read("1.9.11"));
        var expected = ReleasedSiteScript.Exchange(ReleasedSiteScript.EarlierStart);

        foreach (var taskId in new Func<Task<int>>[] { () => Task.FromResult(published.Data.TaskId), () => PublishAsync(published, "1.2.3"), () => RollBackFromANewerOneAsync(published) })
        {
            var id = await taskId();
            var script = (await RunAsync(await RunOfAsync(id)))[1].ScriptBody;

            script.ShouldContain(expected);
            script.ShouldNotContain(ReleasedSiteScript.EarlierStart);
            Decoded(script, "the folder the package was extracted into").ShouldBe(InstallDir, "its variables are filled in as before");
            (await _fixture.Run<IRepository, int>(repository => repository.QueryNoTracking<ServerTaskLog>(l => l.ServerTaskId == id && l.MessageText.Contains("made by an earlier version of Squid")).CountAsync())).ShouldBe(1);
        }

        (await SnapshotOfReleaseAsync(published.Data.ReleaseId)).SnapshotData.ShouldBe(stored, "the release still holds what it was made with");
    }

    private async Task<byte[]> StoreScriptOfReleaseAsync(int releaseId, string script)
    {
        var snapshot = await SnapshotOfReleaseAsync(releaseId);
        var process = UtilService.DecompressFromGzip<DeploymentProcessSnapshotDataDto>(snapshot.SnapshotData);

        process.StepSnapshots[1].ActionSnapshots.Single().Properties[SpecialVariables.Action.ScriptBody] = script;

        var stored = UtilService.CompressToGzip(process);

        await _fixture.Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            (await repository.Query<DeploymentProcessSnapshot>(s => s.Id == snapshot.Id).SingleAsync()).SnapshotData = stored;

            await unitOfWork.SaveChangesAsync();
        });

        return stored;
    }

    private Task<DeploymentProcessSnapshot> SnapshotOfReleaseAsync(int releaseId) => _fixture.Run<IRepository, DeploymentProcessSnapshot>(async repository =>
    {
        var release = await repository.QueryNoTracking<Release>(r => r.Id == releaseId).SingleAsync();

        return await repository.QueryNoTracking<DeploymentProcessSnapshot>(s => s.Id == release.ProjectDeploymentProcessSnapshotId).SingleAsync();
    });

    private Task<int> DeploymentOfAsync(int taskId) => _fixture.Run<IRepository, int>(repository => repository.QueryNoTracking<Deployment>(d => d.TaskId == taskId).Select(d => d.Id).SingleAsync());

    private async Task<int> PublishAsync(Published published, string version)
    {
        var (spaceId, environmentId) = await PlaceOfAsync(published);
        var data = await _fixture.Run<IPublishService, PublishPackageResponseData>(s => s.PublishAsync(new PublishPackageCommand { SpaceId = spaceId, PackageId = "Acme.Web", Version = version, EnvironmentId = environmentId, TargetRoles = [Role], Inputs = new() { ["hostPort"] = "8088" } }, CancellationToken.None));

        (data.ReleaseId == published.Data.ReleaseId).ShouldBe(version == "1.2.3", "a version keeps its release");

        return data.TaskId;
    }

    private async Task<int> RollBackFromANewerOneAsync(Published published)
    {
        var (spaceId, environmentId) = await PlaceOfAsync(published);
        var newer = Zip(("index.html", "<h1>newer</h1>"));

        await _fixture.Run<IBuiltInPackagePushService, PushBuiltInPackageResponseData>(s => s.PushAsync(new PushBuiltInPackageCommand { SpaceId = spaceId, FileName = "Acme.Web.1.2.4.zip", Version = "1.2.4", Content = new MemoryStream(newer), DeclaredSizeBytes = newer.Length }, CancellationToken.None));
        await RunAsync(await RunOfAsync(await PublishAsync(published, "1.2.4")));

        return await _fixture.Run<IRollbackService, int>(async s => (await s.RollbackDeploymentAsync(new RollbackDeploymentCommand { SpaceId = spaceId, ProjectId = published.Data.ProjectId, EnvironmentId = environmentId, ReleaseId = published.Data.ReleaseId }, CancellationToken.None)).TaskId);
    }

    private async Task<Published> RunOfAsync(int taskId) => new(new PublishPackageResponse { Data = new PublishPackageResponseData { TaskId = taskId, DeploymentId = await DeploymentOfAsync(taskId) } }, 0);

    private Task<(int SpaceId, int EnvironmentId)> PlaceOfAsync(Published published) => _fixture.Run<IRepository, (int, int)>(async repository =>
    {
        var deployment = await repository.QueryNoTracking<Deployment>(d => d.Id == published.Data.DeploymentId).SingleAsync();

        return (deployment.SpaceId, deployment.EnvironmentId);
    });

    // The value a script's read_squid_var line was given, decoded the way the script decodes it.
    private static string Decoded(string script, string label)
    {
        var match = System.Text.RegularExpressions.Regex.Match(script, $"read_squid_var \\w+ \"{System.Text.RegularExpressions.Regex.Escape(label)}\" '([A-Za-z0-9+/=]+)'");

        match.Success.ShouldBeTrue($"no read_squid_var line for '{label}' with a Base64 value");

        return Encoding.UTF8.GetString(Convert.FromBase64String(match.Groups[1].Value));
    }

    private sealed record Published(PublishPackageResponse Response, int FeedId)
    {
        public PublishPackageResponseData Data => Response.Data;
    }

    private async Task<Published> PublishAsync(byte[] package, int hostPort)
    {
        var storeId = await _fixture.Run<IPackageStoreService, int>(async s =>
        {
            var store = await s.CreateAsync(new CreatePackageStoreCommand { Name = $"E2E {Guid.NewGuid():N}"[..20], Kind = "FileSystem", Properties = new Dictionary<string, string> { ["Root"] = _storeRoot } }, CancellationToken.None);

            await s.SetDefaultAsync(store.Id, CancellationToken.None);

            return store.Id;
        });

        storeId.ShouldBeGreaterThan(0);

        var (spaceId, environmentId) = await SeedSpaceAsync();

        await _fixture.Run<IBuiltInFeedProvisioner>(p => p.EnsureAsync(spaceId, CancellationToken.None));

        var feedId = (await _fixture.Run<IBuiltInFeedLocator, ExternalFeed>(l => l.GetAsync(spaceId, CancellationToken.None))).Id;
        var push = new PushBuiltInPackageCommand { SpaceId = spaceId, FileName = "Acme.Web.1.2.3.zip", Version = "1.2.3", Content = new MemoryStream(package), DeclaredSizeBytes = package.Length };

        await _fixture.Run<IBuiltInPackagePushService, PushBuiltInPackageResponseData>(s => s.PushAsync(push, CancellationToken.None));

        var command = new PublishPackageCommand { SpaceId = spaceId, PackageId = "Acme.Web", Version = "1.2.3", EnvironmentId = environmentId, TargetRoles = [Role], Inputs = new() { ["hostPort"] = hostPort.ToString() } };
        var data = await _fixture.Run<IPublishService, PublishPackageResponseData>(s => s.PublishAsync(command, CancellationToken.None));

        return new Published(new PublishPackageResponse { Data = data }, feedId);
    }

    private async Task<List<ScriptExecutionRequest>> RunAsync(Published published, ScriptExecutionResult scriptResult = null, string expectedState = TaskState.Success)
    {
        _fixture.ExecutionCapture.Clear();
        _fixture.ExecutionCapture.ResultFactory = request => request.CalamariCommand == "deploy-package"
            ? new ScriptExecutionResult { Success = true, LogLines = [$"##squid[setVariable name='Squid.Action.Package.InstallationDirectoryPath' value='{InstallDir}']"] }
            : scriptResult ?? new ScriptExecutionResult { Success = true };

        var run = _fixture.Run<IDeploymentTaskExecutor>(executor => executor.ProcessAsync(published.Data.TaskId, CancellationToken.None));

        if (expectedState == TaskState.Failed)
            await Should.ThrowAsync<DeploymentScriptException>(() => run);
        else
            await run;

        await _fixture.Run<IServerTaskDataProvider>(async provider =>
        {
            var tasks = await provider.GetAllServerTasksAsync(CancellationToken.None);

            tasks.Single(t => t.Id == published.Data.TaskId).State.ShouldBe(expectedState);
        });

        var captured = _fixture.ExecutionCapture.CapturedRequests.ToList();

        DeleteAcquired(published.Data.DeploymentId);

        return captured;
    }

    private static void DeleteAcquired(int deploymentId)
    {
        var path = PackageAcquisitionServiceExtensions.BuildPackageStoragePath(deploymentId);

        if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
    }

    private async Task<(int SpaceId, int EnvironmentId)> SeedSpaceAsync()
    {
        var spaceId = 0;
        var environmentId = 0;

        await _fixture.Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            var slug = $"e2e{Guid.NewGuid():N}"[..12];
            var space = new Squid.Core.Persistence.Entities.Deployments.Space { Name = slug, Slug = slug, Json = "{}" };

            await repository.InsertAsync(space);
            await unitOfWork.SaveChangesAsync();

            spaceId = space.Id;

            await repository.InsertAsync(new ProjectGroup { Name = "Apps", Slug = $"apps-{slug}", Description = "Apps", SpaceId = spaceId });

            var environment = new Environment { Name = "Prod", Slug = $"prod-{slug}", SpaceId = spaceId, SortOrder = 0 };

            await repository.InsertAsync(environment);

            var lifecycle = new Lifecycle { Name = "Default", Slug = $"default-{slug}", SpaceId = spaceId };

            await repository.InsertAsync(lifecycle);
            await unitOfWork.SaveChangesAsync();

            environmentId = environment.Id;

            var phase = new LifecyclePhase { LifecycleId = lifecycle.Id, Name = "Prod", SortOrder = 0 };

            await repository.InsertAsync(phase);
            await unitOfWork.SaveChangesAsync();
            await repository.InsertAsync(new LifecyclePhaseEnvironment { PhaseId = phase.Id, EnvironmentId = environmentId, TargetType = LifecyclePhaseEnvironmentTargetType.Optional });
            await repository.InsertAsync(new Machine { Name = $"web-{slug}", Slug = $"web-{slug}", IsDisabled = false, Roles = DeploymentTargetFinder.SerializeRoles([Role]), EnvironmentIds = DeploymentTargetFinder.SerializeIds([environmentId]), SpaceId = spaceId, Endpoint = $$"""{"CommunicationStyle":"TentaclePolling","SubscriptionId":"sub-{{slug}}","Thumbprint":"E2E-PUBLISH-{{slug}}"}""" });
            await unitOfWork.SaveChangesAsync();
        });

        return (spaceId, environmentId);
    }
}

/// <summary>
/// The tests that run a whole deployment share one acquisition folder per deployment id (<c>squid-packages/{id}</c>), and every test database starts counting from 1:
/// run at the same time they would overwrite and delete each other's packages, so they take turns.
/// </summary>
public static class PublishCollections
{
    public const string Pipeline = "PublishDeploymentPipeline";

    /// <summary>For tests that change the machine for others: they start when all the others have ended.</summary>
    public const string Alone = "PublishAlone";
}

[CollectionDefinition(PublishCollections.Pipeline)]
public sealed class PublishPipelineCollection;

[CollectionDefinition(PublishCollections.Alone, DisableParallelization = true)]
public sealed class PublishAloneCollection;
