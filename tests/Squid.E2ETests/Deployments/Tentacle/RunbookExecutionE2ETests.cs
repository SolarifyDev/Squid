using System.Linq.Expressions;
using System.Net;
using System.Text.Json;
using Autofac;
using Halibut;
using Mediator.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Shouldly;
using Squid.Core.Jobs.RecurringJobs;
using Squid.Core.Persistence;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DeploymentExecution;
using Squid.Core.Services.DeploymentExecution.Lifecycle;
using Squid.Core.Services.DeploymentExecution.Runbooks;
using Squid.Core.Services.DeploymentExecution.Script;
using Squid.Core.Services.DeploymentExecution.Tentacle;
using Squid.Core.Services.DeploymentExecution.Transport;
using Squid.Core.Services.Deployments.Runbooks;
using Squid.Core.Services.Deployments.Runbooks.Exceptions;
using Squid.Core.Services.Deployments.ServerTask;
using Squid.Core.Services.Deployments.ServerTask.Lease;
using Squid.Core.Services.Deployments.Checkpoints;
using Squid.Core.Services.Jobs;
using Squid.IntegrationTests.Base;
using Squid.IntegrationTests.Helpers;
using Squid.Message.Commands.Deployments.Runbook;
using Squid.Message.Constants;
using Squid.Message.Contracts.Tentacle;
using Squid.Message.Contracts.Tentacle.V2;
using Squid.Message.Enums;
using Squid.Message.Enums.Deployments;
using Squid.Message.Models.Deployments.Runbook;
using Squid.Message.Models.Deployments.Execution;
using Squid.Tentacle.Core;
using Squid.Tentacle.ScriptExecution;
using Xunit;

namespace Squid.E2ETests.Deployments.Tentacle;

public sealed class RunbookListeningE2EFixture : TentacleListeningE2EFixture<RunbookExecutionE2ETests>
{
    protected override string StubReportedOs => AgentOperatingSystems.Linux;

    protected override void RegisterOverrides(ContainerBuilder builder, Microsoft.Extensions.Configuration.IConfiguration configuration)
    {
        base.RegisterOverrides(builder, configuration);
        builder.RegisterType<HttpContextAccessor>().As<IHttpContextAccessor>().SingleInstance();
    }
}

[Trait("Category", "E2E")]
public class RunbookExecutionE2ETests(RunbookListeningE2EFixture fixture)
    : IClassFixture<RunbookListeningE2EFixture>
{
    [Fact]
    public async Task RunNow_ExecutesPinnedVersionAndPersistsResultsWithoutDeployment()
    {
        const string versionAOutput = "runbook-version-a #{Squid.Machine.Name}";
        const string versionBOutput = "runbook-version-b";
        const string versionBError = "runbook-version-b-error";

        var runbook = await CreateRunbookAsync("Runbook execution");
        var actionId = await SeedScriptAsync(runbook.ProcessId, $"echo '{versionAOutput}'");
        var versionA = await PublishAsync(runbook);

        // Run Now must use the published script even if the draft has changed.
        await fixture.Run<SquidDbContext>(db => db.Set<DeploymentActionProperty>()
            .Where(p => p.ActionId == actionId && p.PropertyName == SpecialVariables.Action.ScriptBody)
            .ExecuteUpdateAsync(setters => setters.SetProperty(p => p.PropertyValue,
                $"echo '{versionBOutput}'; echo '{versionBError}' >&2; exit 1")));
        var (runA, jobA) = await QueueAsync(runbook);

        var versionB = await PublishAsync(runbook);
        versionB.Id.ShouldNotBe(versionA.Id);
        await DeliverAsync(jobA).WaitAsync(TimeSpan.FromSeconds(60));

        var (runB, jobB) = await QueueAsync(runbook);
        await DeliverAsync(jobB).WaitAsync(TimeSpan.FromSeconds(60));

        runA.SnapshotId.ShouldBe(versionA.Id);
        runA.SnapshotVersion.ShouldBe(versionA.Version);
        runB.SnapshotId.ShouldBe(versionB.Id);
        runB.SnapshotVersion.ShouldBe(versionB.Version);
        runB.TaskId.ShouldNotBe(runA.TaskId);

        await fixture.Run<IServerTaskService>(async tasks =>
        {
            var taskA = await tasks.GetTaskAsync(runA.TaskId);
            taskA.State.ShouldBe(TaskState.Success);
            taskA.CompletedTime.ShouldNotBeNull();

            var logsA = await tasks.GetTaskLogsAsync(runA.TaskId);
            logsA.Items.ShouldContain(log => log.MessageText.Contains(versionAOutput));
            logsA.Items.ShouldNotContain(log => log.MessageText.Contains(versionBOutput));

            var taskB = await tasks.GetTaskAsync(runB.TaskId);
            taskB.State.ShouldBe(TaskState.Failed);
            taskB.CompletedTime.ShouldNotBeNull();
            taskB.ErrorMessage.ShouldContain(versionBError);

            var logsB = await tasks.GetTaskLogsAsync(runB.TaskId);
            logsB.Items.ShouldContain(log => log.MessageText.Contains(versionBOutput));
            logsB.Items.ShouldContain(log => log.Category == ServerTaskLogCategory.Error
                && log.MessageText.Contains(versionBError));
            logsB.Items.ShouldNotContain(log => log.MessageText.Contains(versionAOutput));
        });

        await fixture.Run<SquidDbContext>(async db =>
        {
            (await db.Set<Release>().AnyAsync(release => release.ProjectId == runbook.ProjectId)).ShouldBeFalse();
            (await db.Set<Deployment>().AnyAsync(deployment => deployment.ProjectId == runbook.ProjectId)).ShouldBeFalse();
        });

        await fixture.Run<IDeploymentLogWriter>(async logWriter =>
        {
            var nodes = await logWriter.GetTreeByTaskIdAsync(runA.TaskId);
            nodes.Single(node => node.ParentId == null).Status.ShouldBe(DeploymentActivityLogNodeStatus.Success);
            nodes.ShouldContain(node => node.NodeType == DeploymentActivityLogNodeType.Action && node.Status == DeploymentActivityLogNodeStatus.Success);
        });
    }

    [Fact]
    public async Task Retention_PrunesHistoryWithoutReplayingTheAcceptedRequest()
    {
        var marker = Path.Combine(Path.GetTempPath(), $"squid-runbook-{Guid.NewGuid():N}.txt");
        var runbook = await CreateRunbookAsync("Runbook retained request");
        await SeedScriptAsync(runbook.ProcessId, $"echo executed >> '{marker}'");
        var snapshot = await PublishAsync(runbook);
        var command = new RunRunbookCommand
        {
            Id = runbook.Id, ProjectId = runbook.ProjectId, SpaceId = runbook.SpaceId,
            EnvironmentId = fixture.EnvironmentId, IdempotencyKey = Guid.NewGuid(), ExpectedSnapshotId = snapshot.Id
        };
        var jobs = new MockSquidBackgroundJobClient { AsyncJobId = Guid.NewGuid().ToString("N") };
        Task<RunRunbookResponse> SubmitAsync() => fixture.Run<IMediator, RunRunbookResponse>(
            mediator => mediator.SendAsync<RunRunbookCommand, RunRunbookResponse>(command), builder =>
            {
                builder.RegisterType<HttpContextAccessor>().As<IHttpContextAccessor>();
                builder.RegisterInstance(jobs).As<ISquidBackgroundJobClient>();
            });

        try
        {
            var responses = await Task.WhenAll(SubmitAsync(), SubmitAsync());
            var run = responses[0].Data;
            responses[1].Data.TaskId.ShouldBe(run.TaskId);
            await DeliverAsync((Expression<Func<IRunbookTaskExecutor, Task>>)jobs.EnqueuedJobs.Single())
                .WaitAsync(TimeSpan.FromSeconds(60));
            (await ReadTaskAsync(run.TaskId)).State.ShouldBe(TaskState.Success);

            var (newer, _) = await QueueAsync(runbook);
            await fixture.Run<SquidDbContext>(async db =>
            {
                var row = await db.Set<Runbook>().SingleAsync(row => row.Id == runbook.Id);
                row.RunRetentionPolicy = new RunbookRunRetentionPolicy(RunbookRunRetentionMode.Runs, 1);
                await db.SaveChangesAsync();
                await db.Set<RunbookRun>().Where(row => row.Id == run.Id).ExecuteUpdateAsync(update =>
                    update.SetProperty(row => row.CreatedDate, DateTimeOffset.UtcNow.AddDays(-1)));
            });
            await fixture.Run<IRunbookRetentionService>(service => service.EnforceAsync(CancellationToken.None));
            await fixture.Run<SquidDbContext>(async db =>
            {
                (await db.Set<RunbookRun>().AnyAsync(row => row.Id == run.Id)).ShouldBeFalse();
                (await db.Set<ServerTask>().AnyAsync(task => task.Id == run.TaskId)).ShouldBeFalse();
                (await db.Set<RunbookRun>().AnyAsync(row => row.Id == newer.Id)).ShouldBeTrue();
            });

            var conflict = await Should.ThrowAsync<RunbookConflictException>(SubmitAsync);
            conflict.Code.ShouldBe("runbook.run_history_pruned");
            jobs.EnqueuedJobs.ShouldHaveSingleItem();
            (await File.ReadAllLinesAsync(marker)).ShouldBe(["executed"]);
        }
        finally
        {
            TryDeleteFile(marker);
        }
    }

    [Fact]
    public async Task Reaper_RetriesCheckpointCleanupAfterWorkerCommittedTheTerminalState()
    {
        var runbook = await CreateRunbookAsync("Runbook checkpoint retry");
        await SeedScriptAsync(runbook.ProcessId, "echo finished");
        await PublishAsync(runbook);
        var (run, _) = await QueueAsync(runbook);

        await Should.ThrowAsync<IOException>(() => fixture.Run<IRunbookTaskExecutor, bool>(async executor =>
        {
            await executor.ProcessAsync(run.TaskId, CancellationToken.None);
            return true;
        }, builder =>
        {
            builder.Register(ctx =>
            {
                var real = ctx.Resolve<DeploymentCheckpointService>();
                var checkpoints = Substitute.For<IDeploymentCheckpointService>();
                checkpoints.EnsureExistsAsync(Arg.Any<int>(), Arg.Any<int?>(), Arg.Any<CancellationToken>())
                    .Returns(call => real.EnsureExistsAsync(call.ArgAt<int>(0), call.ArgAt<int?>(1), call.ArgAt<CancellationToken>(2)));
                checkpoints.DeleteAsync(run.TaskId, Arg.Any<CancellationToken>())
                    .Returns(Task.FromException(new IOException("Checkpoint cleanup failed")));
                return checkpoints;
            }).As<IDeploymentCheckpointService>();
        }));

        (await ReadTaskAsync(run.TaskId)).State.ShouldBe(TaskState.Success);
        await fixture.Run<IServerTaskLeaseReaperService>(reaper => reaper.ReapStaleAsync());
        await fixture.Run<IDeploymentCheckpointService>(async checkpoints =>
            (await checkpoints.LoadAsync(run.TaskId)).ShouldNotBeNull());
        await fixture.Run<SquidDbContext>(db => db.Set<ServerTask>().Where(task => task.Id == run.TaskId)
            .ExecuteUpdateAsync(update => update.SetProperty(task => task.CompletedTime, DateTimeOffset.UtcNow.AddHours(-1))));
        await fixture.Run<IServerTaskLeaseReaperService>(reaper => reaper.ReapStaleAsync());
        await fixture.Run<IDeploymentCheckpointService>(async checkpoints =>
            (await checkpoints.LoadAsync(run.TaskId)).ShouldBeNull());
        (await ReadTaskAsync(run.TaskId)).State.ShouldBe(TaskState.Success);
    }

    [Fact]
    public async Task LegacySnapshot_ExecutesEachActionAcrossItsScopedTargetsBeforeStartingTheNext()
    {
        var runbook = await CreateRunbookAsync("Runbook action order");
        var endpoint = await fixture.Run<SquidDbContext, string>(db => db.Set<Machine>()
            .Where(machine => machine.Id == fixture.TentacleMachineId).Select(machine => machine.Endpoint).SingleAsync());

        await fixture.Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            var data = new TestDataBuilder(repository, unitOfWork);
            var first = await data.CreateMachineAsync(fixture.EnvironmentId, "order-a", "runbook-order", endpoint);
            var second = await data.CreateMachineAsync(fixture.EnvironmentId, "order-b", "runbook-order", endpoint);
            await data.CreateMachineAsync(fixture.EnvironmentId, "order-c", "all-actions", endpoint);
            var disabled = await data.CreateMachineAsync(fixture.EnvironmentId, "order-disabled", "runbook-order", endpoint);
            first.Roles = "[\"runbook-order\",\"all-actions\"]";
            second.Roles = "[\"runbook-order\",\"all-actions\",\"last-action\"]";
            disabled.Roles = second.Roles;
            disabled.IsDisabled = true;
            await repository.UpdateAllAsync(new[] { first, second, disabled });
            await unitOfWork.SaveChangesAsync();

            var step = await data.CreateDeploymentStepAsync(runbook.ProcessId, 1, "Ordered script actions");
            await data.CreateStepPropertiesAsync(step.Id, ("TargetRoles", "runbook-order"));
            for (var order = 1; order <= 3; order++)
            {
                var action = await data.CreateDeploymentActionAsync(step.Id, order, $"Action {order}");
                await data.CreateActionPropertiesAsync(action.Id,
                    (SpecialVariables.Action.ScriptSource, "Inline"),
                    (SpecialVariables.Action.ScriptSyntax, "Bash"),
                    (SpecialVariables.Action.ScriptBody, $"echo ordered-output-{order}"));
                await data.CreateActionMachineRolesAsync(action.Id, order == 3 ? "last-action" : "all-actions");
            }
        });

        await PublishAsync(runbook);
        var (run, job) = await QueueAsync(runbook);
        await DeliverAsync(job).WaitAsync(TimeSpan.FromSeconds(60));

        (await ReadTaskAsync(run.TaskId)).State.ShouldBe(TaskState.Success);
        await fixture.Run<IServerTaskService>(async tasks =>
        {
            var outputs = (await tasks.GetTaskLogsAsync(run.TaskId)).Items
                .Where(log => log.MessageText.StartsWith("ordered-output-", StringComparison.Ordinal))
                .Select(log => (log.MessageText, log.Source))
                .ToList();

            outputs.Where(x => x.Source == "order-a").Select(x => x.MessageText)
                .ShouldBe(new[] { "ordered-output-1", "ordered-output-2" });
            outputs.Where(x => x.Source == "order-b").Select(x => x.MessageText)
                .ShouldBe(new[] { "ordered-output-1", "ordered-output-2", "ordered-output-3" });
            outputs.Select(x => x.Source).ShouldNotContain("order-c");
            outputs.Select(x => x.Source).ShouldNotContain("order-disabled");
        });

        // The run can be accepted while all actions have targets, then lose one while queued.
        // Preflight rejects the run before dispatching partial actions when a required action has no targets.
        var (queued, queuedJob) = await QueueAsync(runbook);
        await fixture.Run<SquidDbContext>(db => db.Set<Machine>()
            .Where(machine => machine.Name == "order-b")
            .ExecuteUpdateAsync(setters => setters.SetProperty(machine => machine.IsDisabled, true)));
        await DeliverAsync(queuedJob).WaitAsync(TimeSpan.FromSeconds(60));

        var rejected = await ReadTaskAsync(queued.TaskId);
        rejected.State.ShouldBe(TaskState.Failed);
        rejected.ErrorMessage.ShouldContain("No eligible target was found for 'Action 3'");
        await fixture.Run<IServerTaskService>(async tasks =>
            (await tasks.GetTaskLogsAsync(queued.TaskId)).Items
            .Where(log => log.MessageText.StartsWith("ordered-output-", StringComparison.Ordinal))
            .ShouldBeEmpty());
    }

    [Fact]
    public async Task MissingCheckpoint_PreventsTentacleFromStartingTheScript()
    {
        var runbook = await CreateRunbookAsync("Runbook checkpoint required");
        var marker = Path.Combine(Path.GetTempPath(), $"squid-runbook-{Guid.NewGuid():N}.started");
        await SeedScriptAsync(runbook.ProcessId, $"touch '{marker}'");
        await PublishAsync(runbook);
        var (run, _) = await QueueAsync(runbook);
        var checkpoints = Substitute.For<IDeploymentCheckpointService>();

        try
        {
            await fixture.Run<IRunbookTaskExecutor, bool>(async executor =>
            {
                await executor.ProcessAsync(run.TaskId, CancellationToken.None);
                return true;
            }, builder => builder.RegisterInstance(checkpoints).As<IDeploymentCheckpointService>());

            await checkpoints.Received(1).EnsureExistsAsync(run.TaskId, null, Arg.Any<CancellationToken>());
            var task = await ReadTaskAsync(run.TaskId);
            task.State.ShouldBe(TaskState.Failed);
            task.ErrorMessage.ShouldContain("No checkpoint exists");
            File.Exists(marker).ShouldBeFalse();
        }
        finally
        {
            TryDeleteFile(marker);
        }
    }

    [Fact]
    public async Task DuplicateDelivery_DuringExecutionAndAfterCancellation_DoesNotDispatchAgain()
    {
        var runbook = await CreateRunbookAsync("Runbook cancellation");
        await SeedScriptAsync(runbook.ProcessId, "echo cancelled");
        await PublishAsync(runbook);
        var (run, job) = await QueueAsync(runbook);

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stopWorker = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var strategy = Substitute.For<IExecutionStrategy>();
        strategy.ExecuteScriptAsync(Arg.Any<ScriptExecutionRequest>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                entered.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, call.Arg<CancellationToken>());
                return new ScriptExecutionResult();
            });

        var firstDelivery = DeliverWithStrategyAsync(run.TaskId, strategy, stopWorker.Token);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await DeliverWithStrategyAsync(run.TaskId, strategy, stopWorker.Token).WaitAsync(TimeSpan.FromSeconds(5));
            (await ReadTaskAsync(run.TaskId)).State.ShouldBe(TaskState.Executing);
        }
        finally
        {
            try
            {
                await stopWorker.CancelAsync();
            }
            catch (Exception ex)
            {
                Serilog.Log.Warning(ex, "Runbook E2E cleanup failed cancelling worker for task {TaskId}", run.TaskId);
            }

            try
            {
                await firstDelivery.WaitAsync(TimeSpan.FromSeconds(30));
            }
            catch (Exception ex)
            {
                Serilog.Log.Warning(ex, "Runbook E2E cleanup failed awaiting first delivery for task {TaskId}", run.TaskId);
            }
        }

        await DeliverAsync(job).WaitAsync(TimeSpan.FromSeconds(60));
        strategy.ReceivedCalls().Count().ShouldBe(1);
        var failed = await ReadTaskAsync(run.TaskId);
        failed.State.ShouldBe(TaskState.Failed);
        failed.CompletedTime.ShouldNotBeNull();
        failed.ErrorMessage.ShouldContain("will not be replayed");
        await fixture.Run<IServerTaskService>(async tasks =>
            (await tasks.GetTaskLogsAsync(run.TaskId)).Items.ShouldNotContain(log => log.MessageText == "cancelled"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MacOSRunbook_RejectedWithoutStartOrTicket_NextRunAcquiresSlot(bool useV2)
    {
        var starts = 0;
        var backend = new LocalScriptService();
        var service = useV2 ? (IScriptService)backend : new BackendScriptServiceAdapter(backend);
        await using var agent = fixture.StartListeningAgent(service, beforeStart: _ =>
        {
            Interlocked.Increment(ref starts);
            return Task.CompletedTask;
        }, reportedOs: AgentOperatingSystems.MacOS);
        var originalEndpoint = await ReadEndpointAsync();
        var runbook = await CreateRunbookAsync("Runbook macOS dispatch limit");
        await SeedScriptAsync(runbook.ProcessId, "echo next-run");
        await PublishAsync(runbook);
        var (rejected, rejectedJob) = await QueueAsync(runbook);
        var (waiting, waitingJob) = await QueueAsync(runbook);

        try
        {
            await UseListeningAgentAsync(agent.ListeningPort.Value, agent.Thumbprint, useV2);
            await DeliverAsync(rejectedJob).WaitAsync(TimeSpan.FromSeconds(20));

            Volatile.Read(ref starts).ShouldBe(0);
            (await ReadTaskAsync(rejected.TaskId)).State.ShouldBe(TaskState.Failed);
            await fixture.Run<IInFlightScriptStore>(async store => (await store.ListAsync(rejected.TaskId)).ShouldBeEmpty());
            await fixture.Run<IServerTaskService>(async tasks =>
                (await tasks.GetTaskLogsAsync(rejected.TaskId)).Items.ShouldContain(line =>
                    line.MessageText.Contains("cannot verify that all script descendants stopped")));

            await SwitchEndpointAsync(originalEndpoint);
            await DeliverAsync(waitingJob).WaitAsync(TimeSpan.FromSeconds(20));
            (await ReadTaskAsync(waiting.TaskId)).State.ShouldBe(TaskState.Success);
        }
        finally
        {
            try
            {
                await SwitchEndpointAsync(originalEndpoint);
            }
            catch (Exception ex)
            {
                Serilog.Log.Warning(ex, "Runbook E2E cleanup failed restoring endpoint after macOS rejection test");
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UserCancelAcrossWorkers_StopsTentacleProcessAndReleasesConcurrencySlot(bool useV2)
    {
        if (OperatingSystem.IsWindows()) return;

        var backend = new LocalScriptService();
        var service = useV2 ? (IScriptService)backend : new BackendScriptServiceAdapter(backend);
        await using var agent = fixture.StartListeningAgent(service);
        var runbook = await CreateRunbookAsync("Runbook remote cancellation");
        var marker = Path.Combine(Path.GetTempPath(), $"squid-runbook-{Guid.NewGuid():N}.pid");
        var actionId = await SeedScriptAsync(runbook.ProcessId,
            $"if [ -s '{marker}' ]; then echo after-cancel; exit 0; fi\necho before-cancel; echo $$ > '{marker}'; exec sleep 120");
        await PublishAsync(runbook);
        var (running, firstJob) = await QueueAsync(runbook);
        var (waiting, waitingJob) = await QueueAsync(runbook);
        var originalEndpoint = await ReadEndpointAsync();
        Task delivery = Task.CompletedTask;

        try
        {
            await UseListeningAgentAsync(agent.ListeningPort.Value, agent.Thumbprint, useV2);
            delivery = DeliverAsync(firstJob);
            using var started = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            while (!File.Exists(marker) || new FileInfo(marker).Length == 0)
            {
                if (delivery.IsFaulted) await delivery;
                if (delivery.IsCompleted)
                {
                    var task = await ReadTaskAsync(running.TaskId);
                    throw new InvalidOperationException($"Runbook finished before its script started ({task.State}): {task.ErrorMessage}");
                }
                await Task.Delay(50, started.Token);
            }
            var pid = int.Parse(await File.ReadAllTextAsync(marker));
            using var process = System.Diagnostics.Process.GetProcessById(pid);
            process.HasExited.ShouldBeFalse();
            await fixture.Run<IInFlightScriptStore>(async store =>
            {
                var script = (await store.ListAsync(running.TaskId)).ShouldHaveSingleItem();
                script.Slot.ActionId.ShouldBe(actionId);
                script.Slot.MachineId.ShouldBe(fixture.TentacleMachineId);
                script.Protocol.ShouldBe(useV2 ? ScriptProtocolVersion.V2 : ScriptProtocolVersion.V1);
                await Should.ThrowAsync<InvalidOperationException>(() => store.RecordOwnedDispatchAsync(running.TaskId,
                    script.Slot, "wrong-owner-ticket", script.Protocol.Value, "wrong-owner"));
                (await store.ListAsync(running.TaskId)).ShouldHaveSingleItem().Ticket.ShouldBe(script.Ticket);
            });
            using var logDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (!await fixture.Run<IServerTaskService, bool>(async tasks =>
                (await tasks.GetTaskLogsAsync(running.TaskId)).Items.Any(line => line.MessageText == "before-cancel")))
                await Task.Delay(100, logDeadline.Token);

            var queue = Substitute.For<ISquidBackgroundJobClient>();
            queue.Schedule(Arg.Any<Expression<Func<IRunbookTaskExecutor, Task>>>(), Arg.Any<TimeSpan>()).Returns("slot-retry");
            await fixture.Run<IRunbookTaskExecutor, bool>(async executor =>
            {
                await executor.ProcessAsync(waiting.TaskId, CancellationToken.None);
                return true;
            }, builder => builder.RegisterInstance(queue).As<ISquidBackgroundJobClient>());
            (await ReadTaskAsync(waiting.TaskId)).State.ShouldBe(TaskState.Pending);
            (await ReadTaskAsync(waiting.TaskId)).JobId.ShouldBe("slot-retry");
            queue.Received(1).Schedule(Arg.Any<Expression<Func<IRunbookTaskExecutor, Task>>>(), Arg.Any<TimeSpan>());

            await fixture.Run<IMediator, CancelRunbookRunResponse>(mediator =>
                mediator.SendAsync<CancelRunbookRunCommand, CancelRunbookRunResponse>(new CancelRunbookRunCommand { RunId = running.Id, SpaceId = running.SpaceId }),
                builder =>
                {
                    builder.RegisterInstance(new TaskCancellationRegistry()).As<ITaskCancellationRegistry>();
                    builder.RegisterType<HttpContextAccessor>().As<IHttpContextAccessor>();
                });
            await delivery.WaitAsync(TimeSpan.FromSeconds(25));
            (await ReadTaskAsync(running.TaskId)).State.ShouldBe(TaskState.Cancelled);
            using var stopped = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await process.WaitForExitAsync(stopped.Token);
            await fixture.Run<IDeploymentCheckpointService>(async checkpoints =>
                (await checkpoints.LoadAsync(running.TaskId)).ShouldBeNull());
            await AssertActivityClosedAsync(running.TaskId);

            // The waiting job must still run the pinned script once the slot is released.
            var (withdrawn, withdrawnJob) = await QueueAsync(runbook);
            await fixture.Run<SquidDbContext>(db => db.Set<DeploymentActionProperty>()
                .Where(p => p.ActionId == actionId && p.PropertyName == SpecialVariables.Action.ScriptBody)
                .ExecuteUpdateAsync(s => s.SetProperty(p => p.PropertyValue, "echo updated")));
            await PublishAsync(runbook);
            await DeliverAsync(waitingJob).WaitAsync(TimeSpan.FromSeconds(15));
            (await ReadTaskAsync(waiting.TaskId)).State.ShouldBe(TaskState.Success);
            await fixture.Run<IServerTaskService>(async tasks =>
                (await tasks.GetTaskLogsAsync(waiting.TaskId)).Items.ShouldContain(line => line.MessageText == "after-cancel"));

            // A queued run must respect an environment restriction added after it was scheduled.
            var otherEnvironment = 0;
            await fixture.Run<IRepository, IUnitOfWork>(async (repo, uow) =>
                otherEnvironment = (await new TestDataBuilder(repo, uow).CreateEnvironmentAsync("Runbook restricted environment")).Id);
            await fixture.Run<IRunbookService>(async service =>
                await service.UpdateRunbookAsync(new UpdateRunbookCommand
                {
                    Id = runbook.Id, ProjectId = runbook.ProjectId, SpaceId = runbook.SpaceId,
                    Runbook = new UpdateRunbookModel { Name = runbook.Name, AllowedEnvironmentIds = [otherEnvironment] }
                }));
            await DeliverAsync(withdrawnJob).WaitAsync(TimeSpan.FromSeconds(60));
            var rejected = await ReadTaskAsync(withdrawn.TaskId);
            rejected.State.ShouldBe(TaskState.Failed);
            rejected.ErrorMessage.ShouldContain("environment is no longer allowed");
        }
        finally
        {
            if (!delivery.IsCompleted)
            {
                try
                {
                    var task = await ReadTaskAsync(running.TaskId);
                    if (!TaskState.IsTerminal(task.State))
                        await fixture.Run<IServerTaskControlService>(control => control.CancelRunbookTaskAsync(running.TaskId));
                    await delivery.WaitAsync(TimeSpan.FromSeconds(30));
                }
                catch (Exception ex)
                {
                    Serilog.Log.Warning(ex, "Runbook E2E cleanup failed cancelling delivery for task {TaskId}", running.TaskId);
                }
            }

            try
            {
                await SwitchEndpointAsync(originalEndpoint);
            }
            catch (Exception ex)
            {
                Serilog.Log.Warning(ex, "Runbook E2E cleanup failed restoring endpoint after remote cancellation test");
            }

            TryDeleteFile(marker);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Reaper_KeepsTicketAndSlotUntilItCanConfirmTheRemoteScriptStopped(bool useV2)
    {
        if (OperatingSystem.IsWindows()) return;

        var attempts = 0;
        var backend = new LocalScriptService
        {
            StopProcessForTests = _ =>
            {
                Interlocked.Increment(ref attempts);
                throw new IOException("Injected process stop failure");
            }
        };
        var service = useV2 ? (IScriptService)backend : new BackendScriptServiceAdapter(backend);
        await using var agent = fixture.StartListeningAgent(service);
        var initialEndpoint = await ReadEndpointAsync();
        var runbook = await CreateRunbookAsync("Runbook lease loss");
        var marker = Path.Combine(Path.GetTempPath(), $"squid-runbook-{Guid.NewGuid():N}.pid");
        await SeedScriptAsync(runbook.ProcessId, $"if [ -s '{marker}' ]; then echo after-recovery; exit 0; fi\necho $$ > '{marker}'; exec sleep 120");
        await PublishAsync(runbook);
        var (run, _) = await QueueAsync(runbook);
        var (waiting, waitingJob) = await QueueAsync(runbook);

        using var lost = new CancellationTokenSource();
        var lease = Substitute.For<IServerTaskLease>();
        lease.IsLost.Returns(_ => lost.IsCancellationRequested);
        lease.LostToken.Returns(lost.Token);
        var keeper = Substitute.For<IServerTaskLeaseKeeper>();
        keeper.Start(run.TaskId, Arg.Any<string>()).Returns(lease);
        Task delivery = Task.CompletedTask;

        try
        {
            await UseListeningAgentAsync(agent.ListeningPort.Value, agent.Thumbprint, useV2);
            delivery = fixture.Run<IRunbookTaskExecutor, bool>(async executor =>
            {
                await executor.ProcessAsync(run.TaskId, CancellationToken.None);
                return true;
            }, builder => builder.RegisterInstance(keeper).As<IServerTaskLeaseKeeper>());

            using var started = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            while (!File.Exists(marker) || new FileInfo(marker).Length == 0)
                await Task.Delay(50, started.Token);
            using var process = System.Diagnostics.Process.GetProcessById(int.Parse(await File.ReadAllTextAsync(marker)));

            await lost.CancelAsync();
            await delivery.WaitAsync(TimeSpan.FromSeconds(10));
            var ticket = await fixture.Run<IInFlightScriptStore, InFlightScript>(async store =>
                (await store.ListAsync(run.TaskId)).ShouldHaveSingleItem());
            ticket.Protocol.ShouldBe(useV2 ? ScriptProtocolVersion.V2 : ScriptProtocolVersion.V1);
            process.HasExited.ShouldBeFalse();

            await AgeLeaseAsync(run.TaskId);
            var unconfirmed = await fixture.Run<IServerTaskLeaseReaperService, int>(reaper => reaper.ReapStaleAsync());
            unconfirmed.ShouldBe(0);
            Volatile.Read(ref attempts).ShouldBeGreaterThan(0);
            process.HasExited.ShouldBeFalse();
            (await ReadTaskAsync(run.TaskId)).State.ShouldBe(TaskState.Executing);
            await fixture.Run<IInFlightScriptStore>(async store =>
                (await store.ListAsync(run.TaskId)).ShouldHaveSingleItem().Ticket.ShouldBe(ticket.Ticket));

            var queue = Substitute.For<ISquidBackgroundJobClient>();
            queue.Schedule(Arg.Any<Expression<Func<IRunbookTaskExecutor, Task>>>(), Arg.Any<TimeSpan>()).Returns("wait-for-recovery");
            await fixture.Run<IRunbookTaskExecutor, bool>(async executor =>
            {
                await executor.ProcessAsync(waiting.TaskId, CancellationToken.None);
                return true;
            }, builder => builder.RegisterInstance(queue).As<ISquidBackgroundJobClient>());
            (await ReadTaskAsync(waiting.TaskId)).State.ShouldBe(TaskState.Pending);
            (await ReadTaskAsync(waiting.TaskId)).JobId.ShouldBe("wait-for-recovery");

            backend.StopProcessForTests = null;
            await AgeLeaseAsync(run.TaskId);
            await fixture.Run<IServerTaskLeaseReaperService>(async reaper => (await reaper.ReapStaleAsync()).ShouldBe(1));
            using var stopped = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await process.WaitForExitAsync(stopped.Token);
            (await ReadTaskAsync(run.TaskId)).State.ShouldBe(TaskState.Failed);
            await fixture.Run<IDeploymentCheckpointService>(async checkpoints =>
                (await checkpoints.LoadAsync(run.TaskId)).ShouldBeNull());
            await AssertActivityClosedAsync(run.TaskId);

            await DeliverAsync(waitingJob).WaitAsync(TimeSpan.FromSeconds(20));
            (await ReadTaskAsync(waiting.TaskId)).State.ShouldBe(TaskState.Success);
            await fixture.Run<IServerTaskService>(async tasks =>
                (await tasks.GetTaskLogsAsync(waiting.TaskId)).Items.ShouldContain(line => line.MessageText == "after-recovery"));
        }
        finally
        {
            backend.StopProcessForTests = null;
            try
            {
                await lost.CancelAsync();
                await delivery.WaitAsync(TimeSpan.FromSeconds(15));
            }
            catch (Exception ex)
            {
                Serilog.Log.Warning(ex, "Runbook E2E cleanup failed stopping delivery for task {TaskId}", run.TaskId);
            }

            try
            {
                if ((await ReadTaskAsync(run.TaskId)).State == TaskState.Executing)
                {
                    await AgeLeaseAsync(run.TaskId);
                    await fixture.Run<IServerTaskLeaseReaperService>(reaper => reaper.ReapStaleAsync());
                }
            }
            catch (Exception ex)
            {
                Serilog.Log.Warning(ex, "Runbook E2E cleanup failed reaping task {TaskId}", run.TaskId);
            }

            try
            {
                var waitingTask = await ReadTaskAsync(waiting.TaskId);
                if (!TaskState.IsTerminal(waitingTask.State))
                {
                    await fixture.Run<IServerTaskControlService>(control => control.CancelRunbookTaskAsync(waiting.TaskId));
                    if ((await ReadTaskAsync(waiting.TaskId)).State == TaskState.Cancelling)
                        await fixture.Run<IServerTaskDataProvider>(tasks => tasks.TransitionStateAsync(waiting.TaskId, TaskState.Cancelling, TaskState.Cancelled));
                }
            }
            catch (Exception ex)
            {
                Serilog.Log.Warning(ex, "Runbook E2E cleanup failed cancelling waiting task {TaskId}", waiting.TaskId);
            }

            try
            {
                await SwitchEndpointAsync(initialEndpoint);
            }
            catch (Exception ex)
            {
                Serilog.Log.Warning(ex, "Runbook E2E cleanup failed restoring endpoint after lease loss test");
            }

            TryDeleteFile(marker);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReaperCancelsADelayedStartAtItsRecordedEndpoint(bool useV2)
    {
        if (OperatingSystem.IsWindows()) return;

        var entered = new TaskCompletionSource<ScriptTicket>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var startReturned = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var originalBackend = new LocalScriptService();
        var service = useV2 ? (IScriptService)originalBackend : new BackendScriptServiceAdapter(originalBackend);
        await using var original = fixture.StartListeningAgent(service, async ticket =>
        {
            entered.TrySetResult(ticket);
            await release.Task;
        }, stopConfirmed => startReturned.TrySetResult(stopConfirmed));
        await using var replacement = fixture.StartListeningAgent(new LocalScriptService());
        var marker = Path.Combine(Path.GetTempPath(), $"squid-delayed-start-{Guid.NewGuid():N}");
        var initialEndpoint = await ReadEndpointAsync();
        Task delivery = Task.CompletedTask;
        using var lost = new CancellationTokenSource();

        try
        {
            await SwitchEndpointAsync(EndpointJson(original.ListeningPort.Value, original.Thumbprint));
            fixture.LifetimeScope.Resolve<IMachineRuntimeCapabilitiesCache>().Invalidate(fixture.TentacleMachineId);

            var runbook = await CreateRunbookAsync("Runbook delayed start");
            await SeedScriptAsync(runbook.ProcessId, $"echo ran > '{marker}'");
            await PublishAsync(runbook);
            var (run, _) = await QueueAsync(runbook);

            var keeper = Substitute.For<IServerTaskLeaseKeeper>();
            var lease = Substitute.For<IServerTaskLease>();
            lease.IsLost.Returns(_ => lost.IsCancellationRequested);
            lease.LostToken.Returns(lost.Token);
            keeper.Start(run.TaskId, Arg.Any<string>()).Returns(lease);
            delivery = fixture.Run<IRunbookTaskExecutor, bool>(async executor =>
            {
                await executor.ProcessAsync(run.TaskId, CancellationToken.None);
                return true;
            }, builder => builder.RegisterInstance(keeper).As<IServerTaskLeaseKeeper>());

            var ticket = await entered.Task.WaitAsync(TimeSpan.FromSeconds(20));
            await fixture.Run<IInFlightScriptStore>(async store =>
            {
                var recorded = (await store.ListAsync(run.TaskId)).ShouldHaveSingleItem();
                recorded.Protocol.ShouldBe(useV2 ? ScriptProtocolVersion.V2 : ScriptProtocolVersion.V1);
                recorded.Ticket.ShouldBe(ticket.TaskId);
                recorded.Endpoint.Thumbprint.ShouldBe(original.Thumbprint);
                recorded.Endpoint.StopFenceEpoch.ShouldNotBeNullOrEmpty();
            });
            await SwitchEndpointAsync(EndpointJson(replacement.ListeningPort.Value, replacement.Thumbprint));
            await fixture.Run<IServerTaskControlService>(control => control.CancelRunbookTaskAsync(run.TaskId));
            await AgeLeaseAsync(run.TaskId);
            await fixture.Run<IServerTaskLeaseReaperService>(async reaper => (await reaper.ReapStaleAsync()).ShouldBe(1));

            (await ReadTaskAsync(run.TaskId)).State.ShouldBe(TaskState.Cancelled);
            await fixture.Run<IDeploymentCheckpointService>(async checkpoints => (await checkpoints.LoadAsync(run.TaskId)).ShouldBeNull());
            originalBackend.GetStatus(new ScriptStatusRequestV2(ticket, 0)).StopConfirmed.ShouldBeTrue();
            await lost.CancelAsync();
            release.TrySetResult();
            (await startReturned.Task.WaitAsync(TimeSpan.FromSeconds(20))).ShouldBeTrue();
            await delivery.WaitAsync(TimeSpan.FromSeconds(20));
            File.Exists(marker).ShouldBeFalse();
        }
        finally
        {
            try
            {
                await lost.CancelAsync();
                release.TrySetResult();
                await delivery.WaitAsync(TimeSpan.FromSeconds(20));
            }
            catch (Exception ex)
            {
                Serilog.Log.Warning(ex, "Runbook E2E cleanup failed stopping delayed start delivery");
            }

            try
            {
                await SwitchEndpointAsync(initialEndpoint);
            }
            catch (Exception ex)
            {
                Serilog.Log.Warning(ex, "Runbook E2E cleanup failed restoring endpoint after delayed start test");
            }

            TryDeleteFile(marker);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LegacyCheckpointCancelsTheLongScriptAndItsDetachedChild(bool useV2)
    {
        if (!OperatingSystem.IsLinux()) return;

        var backend = new LocalScriptService();
        var service = useV2 ? (IScriptService)backend : new BackendScriptServiceAdapter(backend);
        await using var agent = fixture.StartListeningAgent(service);
        var originalEndpoint = await ReadEndpointAsync();
        var marker = Path.Combine(Path.GetTempPath(), $"squid-runbook-child-{Guid.NewGuid():N}.pid");
        var runbook = await CreateRunbookAsync("Runbook legacy checkpoint and long Bash");
        await SeedScriptAsync(runbook.ProcessId, $"#{new string('x', 140_000)}\n"
            + $"setsid /bin/bash -c 'echo \"$$\" > \"$1\"; exec sleep 120' squid-detached '{marker}' >/dev/null 2>&1 & wait");
        await PublishAsync(runbook);

        try
        {
            await UseListeningAgentAsync(agent.ListeningPort.Value, agent.Thumbprint, useV2);
            var (run, job) = await QueueAsync(runbook);
            var delivery = DeliverAsync(job);
            try
            {
                using var started = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                while (!File.Exists(marker) || new FileInfo(marker).Length == 0)
                    await Task.Delay(50, started.Token);

                using var child = System.Diagnostics.Process.GetProcessById(int.Parse(await File.ReadAllTextAsync(marker)));
                child.HasExited.ShouldBeFalse();

                var dispatch = await fixture.Run<IInFlightScriptStore, InFlightScript>(async store =>
                    (await store.ListAsync(run.TaskId)).ShouldHaveSingleItem());
                var legacy = InFlightScriptMap.Add("[]", dispatch.Slot, dispatch.Ticket, dispatch.Protocol!.Value);
                await fixture.Run<SquidDbContext>(db => db.Set<DeploymentExecutionCheckpoint>()
                    .Where(checkpoint => checkpoint.ServerTaskId == run.TaskId)
                    .ExecuteUpdateAsync(s => s.SetProperty(checkpoint => checkpoint.InFlightScriptsJson, legacy)));

                await fixture.Run<IServerTaskControlService>(control => control.CancelRunbookTaskAsync(run.TaskId));
                await delivery.WaitAsync(TimeSpan.FromSeconds(25));

                (await ReadTaskAsync(run.TaskId)).State.ShouldBe(TaskState.Cancelled);
                child.HasExited.ShouldBeTrue();
                await fixture.Run<IDeploymentCheckpointService>(async checkpoints =>
                    (await checkpoints.LoadAsync(run.TaskId)).ShouldBeNull());
            }
            finally
            {
                if (!delivery.IsCompleted)
                {
                    try
                    {
                        await fixture.Run<IServerTaskControlService>(control => control.CancelRunbookTaskAsync(run.TaskId));
                        await delivery.WaitAsync(TimeSpan.FromSeconds(25));
                    }
                    catch (Exception ex)
                    {
                        Serilog.Log.Warning(ex, "Runbook E2E cleanup failed cancelling legacy checkpoint task {TaskId}", run.TaskId);
                    }
                }
            }
        }
        finally
        {
            try
            {
                await SwitchEndpointAsync(originalEndpoint);
            }
            catch (Exception ex)
            {
                Serilog.Log.Warning(ex, "Runbook E2E cleanup failed restoring endpoint after legacy checkpoint test");
            }

            TryDeleteFile(marker);
        }
    }

    private Task<string> ReadEndpointAsync() => fixture.Run<SquidDbContext, string>(db => db.Set<Machine>()
        .Where(machine => machine.Id == fixture.TentacleMachineId).Select(machine => machine.Endpoint).SingleAsync());

    private Task SwitchEndpointAsync(string endpoint) => fixture.Run<SquidDbContext>(db => db.Set<Machine>()
        .Where(machine => machine.Id == fixture.TentacleMachineId).ExecuteUpdateAsync(s => s.SetProperty(machine => machine.Endpoint, endpoint)));

    private static string EndpointJson(int port, string thumbprint) =>
        JsonSerializer.Serialize(new { CommunicationStyle = "TentacleListening", Uri = $"https://localhost:{port}/", Thumbprint = thumbprint });

    private async Task UseListeningAgentAsync(int port, string thumbprint, bool useV2)
    {
        await SwitchEndpointAsync(EndpointJson(port, thumbprint));
        var endpoint = new ServiceEndPoint($"https://localhost:{port}/", thumbprint, Halibut.Diagnostics.HalibutTimeoutsAndLimits.RecommendedValues());
        await fixture.Run<IMachineCapabilitiesRefresher>(async refresher =>
            (await refresher.RefreshFromAgentAsync(fixture.TentacleMachineId, endpoint, CancellationToken.None)).SupportsScriptServiceV2.ShouldBe(useV2));
    }

    private Task AgeLeaseAsync(int taskId) => fixture.Run<SquidDbContext>(db => db.Set<ServerTask>()
        .Where(task => task.Id == taskId).ExecuteUpdateAsync(setters => setters.SetProperty(task => task.LeaseRenewedAt, DateTimeOffset.UtcNow.AddHours(-1))));

    private Task AssertActivityClosedAsync(int taskId) => fixture.Run<IDeploymentLogWriter>(async writer =>
    {
        var nodes = await writer.GetTreeByTaskIdAsync(taskId);
        nodes.Single(node => node.ParentId == null).Status.ShouldBe(DeploymentActivityLogNodeStatus.Failed);
        nodes.ShouldNotContain(node => node.Status == DeploymentActivityLogNodeStatus.Running || node.EndedAt == null);
    });

    [Fact]
    public async Task Recovery_ClosesAbandonedRunsAndPreservesLiveOrConfirmedRuns()
    {
        var runbook = await CreateRunbookAsync("Runbook recovery");
        await SeedScriptAsync(runbook.ProcessId, "echo should-not-replay");
        await PublishAsync(runbook);
        var (abandoned, abandonedJob) = await QueueAsync(runbook);
        var (unconfirmed, unconfirmedJob) = await QueueAsync(runbook);
        var (live, _) = await QueueAsync(runbook);
        var (queued, _) = await QueueAsync(runbook);
        var (recent, _) = await QueueAsync(runbook);
        var old = DateTimeOffset.UtcNow.AddHours(-1);

        try
        {
            // A crash leaves committed rows behind and never executes the worker's finally block.
            await fixture.Run<IServerTaskDataProvider, SquidDbContext>(async (tasks, db) =>
            {
                await tasks.TransitionStateAsync(abandoned.TaskId, TaskState.Pending, TaskState.Executing);
                await db.Set<ServerTask>().Where(task => task.Id == abandoned.TaskId)
                    .ExecuteUpdateAsync(setters => setters
                        .SetProperty(task => task.LeaseRenewedAt, (DateTimeOffset?)null)
                        .SetProperty(task => task.LastModifiedDate, old));

                await db.Set<ServerTask>().Where(task => task.Id == queued.TaskId || task.Id == unconfirmed.TaskId)
                    .ExecuteUpdateAsync(setters => setters.SetProperty(task => task.QueueTime, old));
                await db.Set<ServerTask>().Where(task => task.Id == unconfirmed.TaskId || task.Id == recent.TaskId)
                    .ExecuteUpdateAsync(setters => setters.SetProperty(task => task.JobId, (string)null));
            });

            await fixture.Run<RunbookInterruptedExecutionRecurringJob>(job => job.Execute());
            (await ReadTaskAsync(abandoned.TaskId)).State.ShouldBe(TaskState.Executing);
            await fixture.Run<IServerTaskLeaseReaperService>(async reaper => (await reaper.ReapStaleAsync()).ShouldBe(1));
            await fixture.Run<IServerTaskDataProvider>(tasks => tasks.TransitionStateAsync(live.TaskId, TaskState.Pending, TaskState.Executing));
            await DeliverAsync(abandonedJob).WaitAsync(TimeSpan.FromSeconds(60));
            await DeliverAsync(unconfirmedJob).WaitAsync(TimeSpan.FromSeconds(60));

            var failed = await ReadTaskAsync(abandoned.TaskId);
            failed.State.ShouldBe(TaskState.Failed);
            failed.CompletedTime.ShouldNotBeNull();
            failed.ErrorMessage.ShouldContain("outcome is unknown");
            var dispatchFailed = await ReadTaskAsync(unconfirmed.TaskId);
            dispatchFailed.State.ShouldBe(TaskState.Failed);
            dispatchFailed.ErrorMessage.ShouldContain("dispatch was not confirmed");
            (await ReadTaskAsync(live.TaskId)).State.ShouldBe(TaskState.Executing);
            (await ReadTaskAsync(queued.TaskId)).State.ShouldBe(TaskState.Pending);
            (await ReadTaskAsync(recent.TaskId)).State.ShouldBe(TaskState.Pending);
            await fixture.Run<IServerTaskService>(async tasks =>
            {
                (await tasks.GetTaskLogsAsync(abandoned.TaskId)).Items.ShouldBeEmpty();
                (await tasks.GetTaskLogsAsync(unconfirmed.TaskId)).Items.ShouldBeEmpty();
            });
        }
        finally
        {
            foreach (var taskId in new[] { abandoned.TaskId, unconfirmed.TaskId, live.TaskId, queued.TaskId, recent.TaskId })
            {
                try
                {
                    var current = await ReadTaskAsync(taskId);
                    if (current != null && !TaskState.IsTerminal(current.State))
                    {
                        await fixture.Run<IServerTaskControlService>(control => control.CancelRunbookTaskAsync(taskId));
                        if ((await ReadTaskAsync(taskId))?.State == TaskState.Cancelling)
                            await fixture.Run<IServerTaskDataProvider>(tasks => tasks.TransitionStateAsync(taskId, TaskState.Cancelling, TaskState.Cancelled));
                    }
                }
                catch (Exception ex)
                {
                    Serilog.Log.Warning(ex, "Runbook E2E cleanup failed terminating recovery test task {TaskId}", taskId);
                }
            }
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "Runbook E2E cleanup failed deleting temp file {Path}", path);
        }
    }

    private Task<ServerTask> ReadTaskAsync(int taskId) => fixture.Run<IServerTaskDataProvider, ServerTask>(
        tasks => tasks.GetServerTaskByIdNoTrackingAsync(taskId));

    private Task<bool> DeliverWithStrategyAsync(int taskId, IExecutionStrategy strategy, CancellationToken ct) =>
        fixture.Run<IRunbookTaskExecutor, bool>(async executor =>
        {
            await executor.ProcessAsync(taskId, ct);
            return true;
        }, builder =>
        {
            builder.Register(ctx =>
            {
                var listening = ctx.Resolve<IEnumerable<IDeploymentTransport>>()
                    .Single(transport => transport.CommunicationStyle == CommunicationStyle.TentacleListening);
                var transport = Substitute.For<IDeploymentTransport>();
                transport.Strategy.Returns(strategy);
                transport.Variables.Returns(listening.Variables);
                var registry = Substitute.For<ITransportRegistry>();
                registry.Resolve(CommunicationStyle.TentacleListening).Returns(transport);
                return registry;
            }).As<ITransportRegistry>();
        });

    private async Task<RunbookDto> CreateRunbookAsync(string name)
    {
        Project project = null;
        await fixture.Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            var data = new TestDataBuilder(repository, unitOfWork);
            var variables = await data.CreateVariableSetAsync();
            project = await data.CreateProjectAsync(variables.Id, deploymentProcessId: 0,
                projectGroupId: 1, lifecycleId: 1, name: name);
            await data.UpdateVariableSetOwnerAsync(variables, project.Id);
        });
        return await fixture.Run<IRunbookService, RunbookDto>(service =>
            service.CreateRunbookAsync(new CreateRunbookCommand
            {
                Runbook = new CreateRunbookModel
                {
                    Name = name,
                    ProjectId = project.Id,
                    SpaceId = project.SpaceId
                }
            }));
    }

    private async Task<int> SeedScriptAsync(int processId, string script)
    {
        var actionId = 0;
        await fixture.Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            var data = new TestDataBuilder(repository, unitOfWork);
            var step = await data.CreateDeploymentStepAsync(processId, 1, "Run script");
            await data.CreateStepPropertiesAsync(step.Id, (SpecialVariables.Step.TargetRoles, "linux-server"));
            var action = await data.CreateDeploymentActionAsync(step.Id, 1, "Inline Bash");
            await data.CreateActionPropertiesAsync(action.Id,
                (SpecialVariables.Action.ScriptSource, "Inline"),
                (SpecialVariables.Action.ScriptSyntax, "Bash"),
                (SpecialVariables.Action.ScriptBody, script));
            actionId = action.Id;
        });
        return actionId;
    }

    private Task<RunbookPublishedSnapshotDto> PublishAsync(RunbookDto runbook) =>
        fixture.Run<IRunbookService, RunbookPublishedSnapshotDto>(service =>
            service.PublishRunbookAsync(new PublishRunbookCommand
            {
                Id = runbook.Id,
                ProjectId = runbook.ProjectId,
                SpaceId = runbook.SpaceId
            }));

    private async Task<(RunbookRunDto Run, Expression<Func<IRunbookTaskExecutor, Task>> Job)> QueueAsync(RunbookDto runbook)
    {
        var jobs = new MockSquidBackgroundJobClient { AsyncJobId = Guid.NewGuid().ToString("N") };
        var response = await fixture.Run<IMediator, RunRunbookResponse>(mediator =>
            mediator.SendAsync<RunRunbookCommand, RunRunbookResponse>(new RunRunbookCommand
            {
                Id = runbook.Id,
                ProjectId = runbook.ProjectId,
                SpaceId = runbook.SpaceId,
                EnvironmentId = fixture.EnvironmentId
            }), builder =>
            {
                builder.RegisterType<HttpContextAccessor>().As<IHttpContextAccessor>();
                builder.RegisterInstance(jobs).As<ISquidBackgroundJobClient>();
            });

        response.Code.ShouldBe(HttpStatusCode.Accepted);
        response.Data.State.ShouldBe(TaskState.Pending);
        response.Data.EnvironmentId.ShouldBe(fixture.EnvironmentId);
        var job = (Expression<Func<IRunbookTaskExecutor, Task>>)jobs.EnqueuedJobs.Single();
        return (response.Data, job);
    }

    private Task DeliverAsync(Expression<Func<IRunbookTaskExecutor, Task>> job) =>
        fixture.Run<IRunbookTaskExecutor>(job.Compile());
}
