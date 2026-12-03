using System.Linq.Expressions;
using System.Net;
using Autofac;
using Mediator.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Shouldly;
using Squid.Core.Jobs.RecurringJobs;
using Squid.Core.Persistence;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DeploymentExecution.Runbooks;
using Squid.Core.Services.DeploymentExecution.Script;
using Squid.Core.Services.DeploymentExecution.Transport;
using Squid.Core.Services.Deployments.Runbooks;
using Squid.Core.Services.Deployments.ServerTask;
using Squid.Core.Services.Deployments.ServerTask.Lease;
using Squid.Core.Services.Deployments.Checkpoints;
using Squid.Core.Services.Jobs;
using Squid.IntegrationTests.Base;
using Squid.IntegrationTests.Helpers;
using Squid.Message.Commands.Deployments.Runbook;
using Squid.Message.Constants;
using Squid.Message.Enums;
using Squid.Message.Enums.Deployments;
using Squid.Message.Models.Deployments.Runbook;
using Xunit;

namespace Squid.E2ETests.Deployments.Tentacle;

[Trait("Category", "E2E")]
public class RunbookExecutionE2ETests(TentacleListeningE2EFixture<RunbookExecutionE2ETests> fixture)
    : IClassFixture<TentacleListeningE2EFixture<RunbookExecutionE2ETests>>
{
    [Fact]
    public async Task RunNow_ExecutesPinnedVersionAndPersistsResultsWithoutDeployment()
    {
        const string versionAOutput = "runbook-version-a";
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
        await DeliverAsync(jobA);

        var (runB, jobB) = await QueueAsync(runbook);
        await DeliverAsync(jobB);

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
            await stopWorker.CancelAsync();
            await firstDelivery;
        }

        await DeliverAsync(job);
        strategy.ReceivedCalls().Count().ShouldBe(1);
        var failed = await ReadTaskAsync(run.TaskId);
        failed.State.ShouldBe(TaskState.Failed);
        failed.CompletedTime.ShouldNotBeNull();
        failed.ErrorMessage.ShouldContain("will not be replayed");
        await fixture.Run<IServerTaskService>(async tasks =>
            (await tasks.GetTaskLogsAsync(run.TaskId)).Items.ShouldBeEmpty());
    }

    [Fact]
    public async Task UserCancelAcrossWorkers_StopsTentacleProcessAndReleasesConcurrencySlot()
    {
        var runbook = await CreateRunbookAsync("Runbook remote cancellation");
        var marker = Path.Combine(Path.GetTempPath(), $"squid-runbook-{Guid.NewGuid():N}.pid");
        var actionId = await SeedScriptAsync(runbook.ProcessId, $"echo before-cancel; echo $$ > '{marker}'; exec sleep 120");
        await PublishAsync(runbook);
        var (running, firstJob) = await QueueAsync(runbook);
        var (waiting, _) = await QueueAsync(runbook);
        var delivery = DeliverAsync(firstJob);

        try
        {
            using var started = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            while (!File.Exists(marker) || new FileInfo(marker).Length == 0)
                await Task.Delay(50, started.Token);
            var pid = int.Parse(await File.ReadAllTextAsync(marker));
            using var process = System.Diagnostics.Process.GetProcessById(pid);
            process.HasExited.ShouldBeFalse();
            await fixture.Run<IInFlightScriptStore>(async store => (await store.ListAsync(running.TaskId)).ShouldHaveSingleItem());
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

            // Publish a different version and remove this environment from the whitelist.
            // The waiting job must neither run the new version nor execute in the withdrawn environment.
            await fixture.Run<SquidDbContext>(db => db.Set<DeploymentActionProperty>()
                .Where(p => p.ActionId == actionId && p.PropertyName == SpecialVariables.Action.ScriptBody)
                .ExecuteUpdateAsync(s => s.SetProperty(p => p.PropertyValue, "echo updated")));
            await PublishAsync(runbook);
            var otherEnvironment = 0;
            await fixture.Run<IRepository, IUnitOfWork>(async (repo, uow) =>
                otherEnvironment = (await new TestDataBuilder(repo, uow).CreateEnvironmentAsync("Runbook restricted environment")).Id);
            await fixture.Run<IRunbookService>(async service =>
                await service.UpdateRunbookAsync(new UpdateRunbookCommand
                {
                    Id = runbook.Id, ProjectId = runbook.ProjectId, SpaceId = runbook.SpaceId,
                    Runbook = new UpdateRunbookModel { Name = runbook.Name, AllowedEnvironmentIds = [otherEnvironment] }
                }));
            await fixture.Run<IRunbookTaskExecutor>(executor => executor.ProcessAsync(waiting.TaskId, CancellationToken.None));
            var rejected = await ReadTaskAsync(waiting.TaskId);
            rejected.State.ShouldBe(TaskState.Failed);
            rejected.ErrorMessage.ShouldContain("environment is no longer allowed");
        }
        finally
        {
            if (!delivery.IsCompleted)
            {
                var task = await ReadTaskAsync(running.TaskId);
                if (!TaskState.IsTerminal(task.State))
                    await fixture.Run<IServerTaskControlService>(control => control.CancelRunbookTaskAsync(running.TaskId));
                await delivery.WaitAsync(TimeSpan.FromSeconds(30));
            }
            File.Delete(marker);
        }
    }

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
        await DeliverAsync(abandonedJob);
        await DeliverAsync(unconfirmedJob);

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
        await fixture.Run<IServerTaskControlService>(async control =>
        {
            await control.CancelRunbookTaskAsync(live.TaskId);
            await control.CancelRunbookTaskAsync(queued.TaskId);
            await control.CancelRunbookTaskAsync(recent.TaskId);
        });
        await fixture.Run<IServerTaskDataProvider>(tasks =>
            tasks.TransitionStateAsync(live.TaskId, TaskState.Cancelling, TaskState.Cancelled));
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
