using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DeploymentExecution;
using Squid.Core.Services.DeploymentExecution.Exceptions;
using Squid.Core.Services.Deployments.Release;
using Squid.Core.Services.Deployments.ServerTask;
using Squid.Core.Services.Publishing.Outcomes;
using Squid.E2ETests.Helpers;
using Squid.E2ETests.Infrastructure;
using Squid.IntegrationTests.Helpers;
using Squid.Message.Commands.Deployments.Release;
using Squid.Message.Constants;
using Squid.Message.Contracts.Tentacle;
using Squid.Message.Enums;
using Squid.Message.Models.Publishing;
using Squid.Tentacle.ScriptExecution;
using Shouldly;
using Xunit;

namespace Squid.E2ETests.Deployments.Tentacle;

/// <summary>
/// Deploy a Package Listening-mode communication coverage.
/// Complements <see cref="DeployPackagePipelineE2ETests"/> which uses Polling.
/// </summary>
[Trait("Category", "E2E")]
public class DeployPackageListeningPipelineE2ETests
    : IClassFixture<TentacleListeningE2EFixture<DeployPackageListeningPipelineE2ETests>>, IAsyncLifetime
{
    private const string ActionName = "Deploy a Package";
    private const string PackageId = "Acme.Web";
    private const string PackageVersion = "1.0.0";
    private const string TargetRole = "linux-server";
    private const string MarkerFileName = "deploy-package-listening-marker.txt";
    private const string MarkerContent = "deploy-package-listening-content";

    private readonly TentacleListeningE2EFixture<DeployPackageListeningPipelineE2ETests> _fixture;
    private string _workRoot = string.Empty;

    public DeployPackageListeningPipelineE2ETests(
        TentacleListeningE2EFixture<DeployPackageListeningPipelineE2ETests> fixture)
    {
        _fixture = fixture;
    }

    public async Task InitializeAsync()
    {
        _workRoot = Path.Combine(Path.GetTempPath(), $"squid-deploy-package-listening-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_workRoot);
        var testAssemblyDir = Path.GetDirectoryName(typeof(DeployPackageListeningPipelineE2ETests).Assembly.Location)!;
        CalamariPathHelper.RequireCalamariDirectory(testAssemblyDir);
        await Task.CompletedTask.ConfigureAwait(false);
    }

    public Task DisposeAsync()
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(_workRoot) && Directory.Exists(_workRoot))
                Directory.Delete(_workRoot, recursive: true);
        }
        catch
        {
            // best-effort
        }

        return Task.CompletedTask;
    }

    [Fact]
    [Trait("Category", DeployPackageE2ECategories.Smoke)]
    public async Task DeployPackage_Listening_WithPositiveFeedId_AcquiresAndInstallsSuccessfully()
    {
        _fixture.LogSink.Clear();

        await using var feed = LocalHttpPackageFeed.Start(
            PackageId,
            PackageVersion,
            CreatePackageArchive((MarkerFileName, MarkerContent)));
        var installDir = Path.Combine(_workRoot, "success");
        Directory.CreateDirectory(installDir);

        var serverTaskId = await SeedDeploymentAsync(feed, installDir).ConfigureAwait(false);
        await ExecutePipelineAsync(serverTaskId).ConfigureAwait(false);
        await AssertTaskStateAsync(serverTaskId, TaskState.Success).ConfigureAwait(false);

        _fixture.LogSink.ContainsMessage("Package acquired:").ShouldBeTrue();
        _fixture.LogSink.ContainsMessage("DeployPackage: installed to").ShouldBeTrue();
        (await File.ReadAllTextAsync(Path.Combine(installDir, MarkerFileName)).ConfigureAwait(false))
            .ShouldBe(MarkerContent);
    }


    /// <summary>Tier: high fidelity (the server's pipeline, a listening agent, the real squid-calamari and bash). The scripts of a package run unless the step says they do not.</summary>
    [Theory]
    [Trait("Category", DeployPackageE2ECategories.Smoke)]
    [InlineData(null, true)]
    [InlineData("False", false)]
    public async Task DeployPackage_Listening_LeavesThePackagesScriptsOut_WhenTheStepSaysSo(string says, bool run)
    {
        await using var feed = LocalHttpPackageFeed.Start(PackageId, PackageVersion, CreatePackageArchive((MarkerFileName, MarkerContent), ("PreDeploy.sh", "echo ran > pre.txt\n"), ("PostDeploy.sh", "echo ran > post.txt\n")));

        var installDir = Path.Combine(_workRoot, $"scripts-{run}");
        Directory.CreateDirectory(installDir);

        var serverTaskId = await SeedDeploymentAsync(feed, installDir, extraActionProperties: says == null ? null : [(SpecialVariables.Action.PackageRunScripts, says)]).ConfigureAwait(false);
        await ExecutePipelineAsync(serverTaskId).ConfigureAwait(false);
        await AssertTaskStateAsync(serverTaskId, TaskState.Success).ConfigureAwait(false);

        File.Exists(Path.Combine(installDir, MarkerFileName)).ShouldBeTrue();
        File.Exists(Path.Combine(installDir, "pre.txt")).ShouldBe(run, "PreDeploy.sh of the package");
        File.Exists(Path.Combine(installDir, "post.txt")).ShouldBe(run, "PostDeploy.sh of the package");
    }

    /// <summary>
    /// Tier: high fidelity, but for the older squid-calamari, which a small script stands in for. Two servers get the package: the one with the older agent stops before unpacking and
    /// its reason is kept with the task under its own name; the one with a current agent was judged by itself and has the package.
    /// </summary>
    [Fact]
    [Trait("Category", DeployPackageE2ECategories.Smoke)]
    public async Task DeployPackage_Listening_AnOlderAgentStops_AndItsReasonIsKept_WhileACurrentOneInstalls()
    {
        await using var feed = LocalHttpPackageFeed.Start(PackageId, PackageVersion, CreatePackageArchive((MarkerFileName, MarkerContent), ("PreDeploy.sh", "echo ran > pre.txt\n")));

        var installDir = Path.Combine(_workRoot, "mixed");
        var marker = Path.Combine(installDir, MarkerFileName);
        Directory.CreateDirectory(installDir);

        var olderCalamari = StageOlderCalamari();

        // A failed server stops the others of its step, so the older one starts once the current one has installed.
        await using var older = _fixture.StartListeningAgent(new AgentWithTools(new LocalScriptService(), olderCalamari), beforeStart: _ => WaitForFileAsync(marker));

        var olderId = await AddMachineAsync(older).ConfigureAwait(false);
        var serverTaskId = await SeedDeploymentAsync(feed, installDir, extraActionProperties: [(SpecialVariables.Action.PackageRunScripts, "False")]).ConfigureAwait(false);

        try
        {
            await ExecutePipelineAsync(serverTaskId).ConfigureAwait(false);
        }
        finally
        {
            await DisableMachineAsync(olderId).ConfigureAwait(false);
        }

        await AssertTaskStateAsync(serverTaskId, TaskState.Failed).ConfigureAwait(false);

        var outcome = (await OutcomesAsync(serverTaskId).ConfigureAwait(false)).ShouldHaveSingleItem();

        outcome.MachineId.ShouldBe(olderId);
        outcome.FailureCode.ShouldBe(PublishFailureCodes.AgentTooOld);
        outcome.FailureDetail.ShouldBeNull();
        File.Exists(Path.Combine(olderCalamari, "asked")).ShouldBeTrue("the older squid-calamari was asked what it knows");
        File.Exists(Path.Combine(olderCalamari, "unpacked")).ShouldBeFalse("the older squid-calamari must not be told to unpack");
        File.Exists(marker).ShouldBeTrue("the current agent installs the package");
        File.Exists(Path.Combine(installDir, "pre.txt")).ShouldBeFalse("PreDeploy.sh of the package");
    }

    private string StageOlderCalamari()
    {
        var folder = Path.Combine(_workRoot, "older-tools");
        var program = Path.Combine(folder, CalamariPathHelper.BinaryName);
        Directory.CreateDirectory(folder);

        File.WriteAllText(program, $"#!/usr/bin/env bash\nif [ \"${{2:-}}\" = \"--help\" ]; then : > '{folder}/asked'; echo 'Usage: deploy-package --archive --variables'; else : > '{folder}/unpacked'; fi\n");
        File.SetUnixFileMode(program, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        return folder;
    }

    private static async Task WaitForFileAsync(string path)
    {
        for (var i = 0; i < 600 && !File.Exists(path); i++) await Task.Delay(100).ConfigureAwait(false);
    }

    private async Task<int> AddMachineAsync(TentacleStub agent)
    {
        var name = $"older-agent-{Guid.NewGuid():N}";
        var endpoint = JsonSerializer.Serialize(new { CommunicationStyle = "TentacleListening", Uri = $"https://localhost:{agent.ListeningPort}/", agent.Thumbprint });
        var machine = new Machine { Name = name, Slug = name, Roles = $"[\"{TargetRole}\"]", EnvironmentIds = $"[{_fixture.EnvironmentId}]", Endpoint = endpoint, SpaceId = 1 };

        await _fixture.Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            await repository.InsertAsync(machine).ConfigureAwait(false);
            await unitOfWork.SaveChangesAsync().ConfigureAwait(false);
        }).ConfigureAwait(false);

        return machine.Id;
    }

    // The class shares one server: its other tests deploy to the current agent alone.
    private Task DisableMachineAsync(int id) => _fixture.Run<IRepository>(repository => repository.ExecuteUpdateAsync<Machine>(m => m.Id == id, s => s.SetProperty(m => m.IsDisabled, true), CancellationToken.None));

    private Task<List<PublishOutcome>> OutcomesAsync(int serverTaskId) => _fixture.Run<IRepository, List<PublishOutcome>>(async repository =>
    {
        var json = await repository.QueryNoTracking<ServerTask>(t => t.Id == serverTaskId).Select(t => t.JSON).SingleAsync().ConfigureAwait(false);

        return PublishOutcomeJson.Read(json).ToList();
    });

    /// <summary>An agent whose scripts find the programs of one folder first.</summary>
    private sealed class AgentWithTools(IScriptService inner, string folder) : IScriptService
    {
        public ScriptStatusResponse StartScript(StartScriptCommand command)
        {
            var body = $"export PATH='{folder}':\"$PATH\"\n{command.ScriptBody}";

            return inner.StartScript(new StartScriptCommand(command.ScriptTicket, body, command.Isolation, command.ScriptIsolationMutexTimeout, command.IsolationMutexName, command.Arguments, command.TaskId, command.DurationToWaitForScriptToFinish, command.Files.ToArray()) { ScriptSyntax = command.ScriptSyntax, RequireProcessTreeStop = command.RequireProcessTreeStop });
        }

        public ScriptStatusResponse GetStatus(ScriptStatusRequest request) => inner.GetStatus(request);

        public ScriptStatusResponse CompleteScript(CompleteScriptCommand command) => inner.CompleteScript(command);

        public ScriptStatusResponse CancelScript(CancelScriptCommand command) => inner.CancelScript(command);
    }




    private async Task<int> SeedDeploymentAsync(
        LocalHttpPackageFeed feed,
        string installDir,
        string packageVersion = PackageVersion,
        (string Name, string Value)[] extraActionProperties = null,
        (string Name, string Value)[] projectVariables = null,
        bool skipExternalFeed = false,
        int? feedIdOverride = null)
    {
        var serverTaskId = 0;
        await _fixture.Run<IRepository, IUnitOfWork, IReleaseService>(async (repository, unitOfWork, releaseService) =>
        {
            var builder = new TestDataBuilder(repository, unitOfWork);
            var variableSet = await builder.CreateVariableSetAsync().ConfigureAwait(false);
            var project = await builder.CreateProjectAsync(variableSet.Id).ConfigureAwait(false);
            await builder.UpdateVariableSetOwnerAsync(variableSet, project.Id).ConfigureAwait(false);

            if (projectVariables is { Length: > 0 })
            {
                foreach (var variable in projectVariables)
                {
                    await builder.CreateVariableAsync(variableSet.Id, variable.Name, variable.Value)
                        .ConfigureAwait(false);
                }
            }

            var process = await builder.CreateDeploymentProcessAsync().ConfigureAwait(false);
            await builder.UpdateProjectProcessIdAsync(project, process.Id).ConfigureAwait(false);

            var step = await builder.CreateDeploymentStepAsync(process.Id, 1, "Deploy Package Listening Step")
                .ConfigureAwait(false);
            await builder.CreateStepPropertiesAsync(step.Id,
                (SpecialVariables.Step.TargetRoles, TargetRole),
                (SpecialVariables.Step.Timeout, "120")).ConfigureAwait(false);

            var action = await builder.CreateDeploymentActionAsync(
                step.Id, 1, ActionName, actionType: SpecialVariables.ActionTypes.TentaclePackage)
                .ConfigureAwait(false);
            await builder.CreateActionMachineRolesAsync(action.Id, TargetRole).ConfigureAwait(false);

            int feedId;
            if (skipExternalFeed)
            {
                feedId = feedIdOverride ?? 0;
            }
            else
            {
                var feedSuffix = Guid.NewGuid().ToString("N")[..6];
                var externalFeed = new ExternalFeed
                {
                    Name = $"Local NuGet Listening {feedSuffix}",
                    Slug = $"local-nuget-listening-{feedSuffix}",
                    FeedType = "NuGet",
                    FeedUri = feed.BaseUri.ToString().TrimEnd('/'),
                    Username = string.Empty,
                    Password = string.Empty,
                    SpaceId = 1,
                    PackageAcquisitionLocationOptions = string.Empty,
                    Properties = string.Empty
                };
                await repository.InsertAsync(externalFeed).ConfigureAwait(false);
                await unitOfWork.SaveChangesAsync().ConfigureAwait(false);
                feedId = feedIdOverride ?? externalFeed.Id;
            }

            var actionProps = new List<(string Name, string Value)>
            {
                (SpecialVariables.Action.PackageFeedId, feedId.ToString()),
                (SpecialVariables.Action.PackageId, PackageId),
                (SpecialVariables.Action.InstallationDirectoryMode, "Custom"),
                (SpecialVariables.Action.CustomInstallationDirectory, installDir),
                (SpecialVariables.Action.PackageVersion, packageVersion)
            };
            if (extraActionProperties is { Length: > 0 })
                actionProps.AddRange(extraActionProperties);
            await builder.CreateActionPropertiesAsync(action.Id, actionProps.ToArray()).ConfigureAwait(false);

            var channel = await builder.CreateChannelAsync(project.Id, project.LifecycleId).ConfigureAwait(false);
            Release releaseEntity;
            if (feedId > 0)
            {
                var created = await releaseService.CreateReleaseAsync(new CreateReleaseCommand
                {
                    Version = $"1.0.{Guid.NewGuid().ToString("N")[..6]}",
                    ProjectId = project.Id,
                    ChannelId = channel.Id,
                    SpaceId = 1,
                    SelectedPackages =
                    [
                        new CreateReleaseSelectedPackageDto
                        {
                            ActionName = ActionName,
                            PackageReferenceName = PackageId,
                            FeedId = feedId,
                            Version = packageVersion
                        }
                    ]
                }).ConfigureAwait(false);

                releaseEntity = await repository.Query<Release>(r => r.Id == created.Release.Id)
                    .FirstOrDefaultAsync()
                    .ConfigureAwait(false);
                releaseEntity.ShouldNotBeNull();
            }
            else
            {
                releaseEntity = await builder.CreateReleaseAsync(project.Id, channel.Id, $"0.0.{Guid.NewGuid().ToString("N")[..6]}")
                    .ConfigureAwait(false);
                await repository.InsertAsync(new ReleaseSelectedPackage
                {
                    ReleaseId = releaseEntity.Id,
                    FeedId = 0,
                    ActionName = ActionName,
                    PackageReferenceName = PackageId,
                    Version = packageVersion
                }).ConfigureAwait(false);
                await unitOfWork.SaveChangesAsync().ConfigureAwait(false);
            }
            var deployment = new Deployment
            {
                Name = $"Deploy Package Listening E2E {Guid.NewGuid().ToString("N")[..6]}",
                SpaceId = 1,
                ChannelId = channel.Id,
                ProjectId = project.Id,
                ReleaseId = releaseEntity.Id,
                EnvironmentId = _fixture.EnvironmentId,
                DeployedBy = 1,
                CreatedDate = DateTimeOffset.UtcNow,
                Json = string.Empty
            };
            await repository.InsertAsync(deployment).ConfigureAwait(false);
            await unitOfWork.SaveChangesAsync().ConfigureAwait(false);

            var serverTask = new ServerTask
            {
                Name = $"Deploy Package Listening Task {Guid.NewGuid().ToString("N")[..6]}",
                Description = "Deploy a Package Listening E2E",
                QueueTime = DateTimeOffset.UtcNow,
                State = TaskState.Pending,
                ServerTaskType = "Deploy",
                ProjectId = project.Id,
                EnvironmentId = _fixture.EnvironmentId,
                SpaceId = 1,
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
            await repository.InsertAsync(serverTask).ConfigureAwait(false);
            await unitOfWork.SaveChangesAsync().ConfigureAwait(false);

            deployment.TaskId = serverTask.Id;
            await repository.UpdateAsync(deployment).ConfigureAwait(false);
            await unitOfWork.SaveChangesAsync().ConfigureAwait(false);
            serverTaskId = serverTask.Id;
        }).ConfigureAwait(false);

        return serverTaskId;
    }

    private async Task ExecutePipelineAsync(int serverTaskId)
    {
        await _fixture.Run<IDeploymentTaskExecutor>(async executor =>
        {
            try
            {
                await executor.ProcessAsync(serverTaskId, CancellationToken.None).ConfigureAwait(false);
            }
            catch (DeploymentScriptException)
            {
            }
            catch (DeploymentAbortedException)
            {
            }
        }).ConfigureAwait(false);
    }

    private async Task AssertTaskStateAsync(int serverTaskId, string expectedState)
    {
        await _fixture.Run<IServerTaskDataProvider>(async provider =>
        {
            var task = await provider.GetServerTaskByIdAsync(serverTaskId, CancellationToken.None).ConfigureAwait(false);
            task.ShouldNotBeNull($"ServerTask {serverTaskId} not found");
            task.State.ShouldBe(expectedState, $"Expected '{expectedState}' but got '{task.State}'");
        }).ConfigureAwait(false);
    }

    private static byte[] CreatePackageArchive(params (string FileName, string Content)[] files)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var file in files)
            {
                var entry = zip.CreateEntry(file.FileName, CompressionLevel.Optimal);
                using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                writer.Write(file.Content);
            }
        }

        return ms.ToArray();
    }
}
