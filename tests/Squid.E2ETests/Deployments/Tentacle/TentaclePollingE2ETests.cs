using System.Linq.Expressions;
using System.Net;
using System.Text.Json;
using Autofac;
using Mediator.Net;
using Microsoft.AspNetCore.Http;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DeploymentExecution;
using Squid.Core.Services.DeploymentExecution.Exceptions;
using Squid.Core.Services.DeploymentExecution.Runbooks;
using Squid.Core.Services.Deployments.Runbooks;
using Squid.Core.Services.Deployments.ServerTask;
using Squid.Core.Services.Jobs;
using Squid.E2ETests.Infrastructure;
using Squid.IntegrationTests.Base;
using Squid.IntegrationTests.Helpers;
using Squid.Message.Commands.Deployments.Runbook;
using Squid.Message.Constants;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Runbook;
using Squid.Message.Requests.Deployments.Runbook;
using Shouldly;
using Xunit;

namespace Squid.E2ETests.Deployments.Tentacle;

public sealed class RunbookPollingE2EFixture : TentaclePollingE2EFixture<TentaclePollingE2ETests>
{
    protected override string StubReportedOs => AgentOperatingSystems.Linux;
}

[Trait("Category", "E2E")]
public class TentaclePollingE2ETests
    : IClassFixture<RunbookPollingE2EFixture>
{
    private readonly RunbookPollingE2EFixture _fixture;

    public TentaclePollingE2ETests(RunbookPollingE2EFixture fixture)
    {
        _fixture = fixture;
    }

    [Theory]
    [InlineData(0, TaskState.Success)]
    [InlineData(1, TaskState.Failed)]
    [InlineData(0, TaskState.Cancelled)]
    public async Task Runbook_PollingOnlyEnvironment_ExecutesPublishedScriptAndPersistsResult(int exitCode, string expectedState)
    {
        const string output = "runbook-polling-output";
        var cancel = expectedState == TaskState.Cancelled;
        var marker = Path.Combine(Path.GetTempPath(), $"squid-polling-runbook-{Guid.NewGuid():N}.pid");
        var script = cancel ? $"echo $$ > '{marker}'; exec sleep 120" : $"echo '{output}'; exit {exitCode}";
        Project project = null;
        await _fixture.Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            var data = new TestDataBuilder(repository, unitOfWork);
            var variables = await data.CreateVariableSetAsync();
            project = await data.CreateProjectAsync(variables.Id);
            await data.UpdateVariableSetOwnerAsync(variables, project.Id);
        });

        var runbook = await _fixture.Run<IRunbookService, RunbookDto>(service =>
            service.CreateRunbookAsync(new CreateRunbookCommand
            {
                Runbook = new CreateRunbookModel
                {
                    Name = "Polling Runbook",
                    ProjectId = project.Id,
                    SpaceId = project.SpaceId
                }
            }));

        await _fixture.Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            var data = new TestDataBuilder(repository, unitOfWork);
            var step = await data.CreateDeploymentStepAsync(runbook.ProcessId, 1, "Run script");
            await data.CreateStepPropertiesAsync(step.Id, (SpecialVariables.Step.TargetRoles, "linux-server"));
            var action = await data.CreateDeploymentActionAsync(step.Id, 1, "Inline Bash");
            await data.CreateActionPropertiesAsync(action.Id,
                (SpecialVariables.Action.ScriptSource, "Inline"),
                (SpecialVariables.Action.ScriptSyntax, "Bash"),
                (SpecialVariables.Action.ScriptBody, script));
        });

        var published = await _fixture.Run<IRunbookService, RunbookPublishedSnapshotDto>(service =>
            service.PublishRunbookAsync(new PublishRunbookCommand
            {
                Id = runbook.Id,
                ProjectId = project.Id,
                SpaceId = project.SpaceId
            }));

        var jobs = new MockSquidBackgroundJobClient { AsyncJobId = Guid.NewGuid().ToString("N") };
        var run = await _fixture.Run<IMediator, RunbookRunDto>(async mediator =>
        {
            var eligible = await mediator.RequestAsync<GetRunbookEligibleEnvironmentsRequest, GetRunbookEligibleEnvironmentsResponse>(
                new GetRunbookEligibleEnvironmentsRequest { Id = runbook.Id, ProjectId = project.Id, SpaceId = project.SpaceId });
            eligible.Data.Environments.Select(environment => environment.Id).ShouldBe([_fixture.EnvironmentId]);

            var response = await mediator.SendAsync<RunRunbookCommand, RunRunbookResponse>(new RunRunbookCommand
            {
                Id = runbook.Id,
                ProjectId = project.Id,
                SpaceId = project.SpaceId,
                EnvironmentId = _fixture.EnvironmentId
            });
            response.Code.ShouldBe(HttpStatusCode.Accepted);
            return response.Data;
        }, builder =>
        {
            builder.RegisterType<HttpContextAccessor>().As<IHttpContextAccessor>();
            builder.RegisterInstance(jobs).As<ISquidBackgroundJobClient>();
        });

        run.State.ShouldBe(TaskState.Pending);
        run.SnapshotId.ShouldBe(published.Id);
        var job = (Expression<Func<IRunbookTaskExecutor, Task>>)jobs.EnqueuedJobs.Single();
        var delivery = _fixture.Run<IRunbookTaskExecutor>(job.Compile());
        if (cancel)
        {
            try
            {
                using var started = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                while (!File.Exists(marker) || new FileInfo(marker).Length == 0)
                    await Task.Delay(50, started.Token);

                using var process = System.Diagnostics.Process.GetProcessById(int.Parse(await File.ReadAllTextAsync(marker)));
                process.HasExited.ShouldBeFalse();
                await _fixture.Run<IServerTaskControlService>(control => control.CancelRunbookTaskAsync(run.TaskId))
                    .WaitAsync(TimeSpan.FromSeconds(30));
                await delivery.WaitAsync(TimeSpan.FromSeconds(30));

                using var stopped = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await process.WaitForExitAsync(stopped.Token);
            }
            finally
            {
                if (!delivery.IsCompleted)
                {
                    try
                    {
                        await _fixture.Run<IServerTaskControlService>(control => control.CancelRunbookTaskAsync(run.TaskId))
                            .WaitAsync(TimeSpan.FromSeconds(10));
                        await delivery.WaitAsync(TimeSpan.FromSeconds(10));
                    }
                    catch (Exception ex)
                    {
                        Serilog.Log.Warning(ex, "Polling E2E cleanup failed for runbook task {TaskId}", run.TaskId);
                    }
                }

                try { File.Delete(marker); }
                catch (IOException ex) { Serilog.Log.Warning(ex, "Could not remove Polling E2E marker"); }
            }
        }

        await delivery.WaitAsync(TimeSpan.FromSeconds(60));

        await _fixture.Run<IServerTaskService>(async tasks =>
        {
            var task = await tasks.GetTaskAsync(run.TaskId);
            task.State.ShouldBe(expectedState);
            if (cancel) return;

            var logs = await tasks.GetTaskLogsAsync(run.TaskId);
            logs.Items.ShouldContain(log => log.MessageText.Contains(output));
        });
    }

    [Fact]
    public async Task Polling_EchoScript_Success()
    {
        var serverTaskId = await SeedRunScriptAsync("echo 'hello-from-tentacle-polling'");

        await ExecutePipelineAsync(serverTaskId);

        await AssertTaskStateAsync(serverTaskId, TaskState.Success);
        _fixture.LogSink.ContainsMessage("hello-from-tentacle-polling").ShouldBeTrue(
            "Expected script output in logs");
    }

    [Fact]
    public async Task Polling_NonZeroExitCode_TaskFails()
    {
        var serverTaskId = await SeedRunScriptAsync("exit 1");

        await ExecutePipelineAsync(serverTaskId);

        await AssertTaskStateAsync(serverTaskId, TaskState.Failed);
    }

    [Fact]
    public async Task Polling_MultiLineOutput_AllCaptured()
    {
        var script = """
            echo 'line-one'
            echo 'line-two'
            echo 'line-three'
            """;

        var serverTaskId = await SeedRunScriptAsync(script);

        await ExecutePipelineAsync(serverTaskId);

        await AssertTaskStateAsync(serverTaskId, TaskState.Success);
        _fixture.LogSink.ContainsMessage("line-one").ShouldBeTrue();
        _fixture.LogSink.ContainsMessage("line-two").ShouldBeTrue();
        _fixture.LogSink.ContainsMessage("line-three").ShouldBeTrue();
    }

    [Fact]
    public async Task Polling_MultipleScripts_Sequential_BothSucceed()
    {
        var task1 = await SeedRunScriptAsync("echo 'first-deployment'");
        await ExecutePipelineAsync(task1);
        await AssertTaskStateAsync(task1, TaskState.Success);
        _fixture.LogSink.ContainsMessage("first-deployment").ShouldBeTrue();

        var task2 = await SeedRunScriptAsync("echo 'second-deployment'");
        await ExecutePipelineAsync(task2);
        await AssertTaskStateAsync(task2, TaskState.Success);
        _fixture.LogSink.ContainsMessage("second-deployment").ShouldBeTrue();
    }

    [Fact]
    public async Task Polling_StderrOutput_CapturedInLogs()
    {
        var serverTaskId = await SeedRunScriptAsync("echo 'stderr-message' >&2");

        await ExecutePipelineAsync(serverTaskId);

        await AssertTaskStateAsync(serverTaskId, TaskState.Success);
        _fixture.LogSink.ContainsMessage("stderr-message").ShouldBeTrue(
            "Expected stderr output in logs");
    }

    // ========================================================================
    // Seeder
    // ========================================================================

    private async Task<int> SeedRunScriptAsync(string scriptBody)
    {
        _fixture.LogSink.Clear();

        var serverTaskId = 0;

        await _fixture.Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            var builder = new TestDataBuilder(repository, unitOfWork);

            var variableSet = await builder.CreateVariableSetAsync().ConfigureAwait(false);
            var project = await builder.CreateProjectAsync(variableSet.Id).ConfigureAwait(false);
            await builder.UpdateVariableSetOwnerAsync(variableSet, project.Id).ConfigureAwait(false);

            var process = await builder.CreateDeploymentProcessAsync().ConfigureAwait(false);
            await builder.UpdateProjectProcessIdAsync(project, process.Id).ConfigureAwait(false);

            var step = await builder.CreateDeploymentStepAsync(process.Id, 1, "Tentacle Script Step").ConfigureAwait(false);
            await builder.CreateStepPropertiesAsync(step.Id, ("Squid.Action.TargetRoles", "linux-server")).ConfigureAwait(false);

            var action = await builder.CreateDeploymentActionAsync(step.Id, 1, "Run Script", actionType: "Squid.Script").ConfigureAwait(false);
            await builder.CreateActionMachineRolesAsync(action.Id, "linux-server").ConfigureAwait(false);
            await builder.CreateActionPropertiesAsync(action.Id,
                ("Squid.Action.Script.ScriptBody", scriptBody),
                ("Squid.Action.Script.Syntax", "Bash")).ConfigureAwait(false);

            var channel = await builder.CreateChannelAsync(project.Id, project.LifecycleId).ConfigureAwait(false);
            var release = await builder.CreateReleaseAsync(project.Id, channel.Id, "1.0.0").ConfigureAwait(false);

            var deployment = new Deployment
            {
                Name = $"Tentacle Polling Deployment {Guid.NewGuid().ToString("N")[..6]}",
                SpaceId = 1,
                ChannelId = channel.Id,
                ProjectId = project.Id,
                ReleaseId = release.Id,
                EnvironmentId = _fixture.EnvironmentId,
                DeployedBy = 1,
                CreatedDate = DateTimeOffset.UtcNow,
                Json = string.Empty
            };

            await repository.InsertAsync(deployment).ConfigureAwait(false);
            await unitOfWork.SaveChangesAsync().ConfigureAwait(false);

            var serverTask = new ServerTask
            {
                Name = $"Tentacle Polling Task {Guid.NewGuid().ToString("N")[..6]}",
                Description = "Tentacle Polling E2E",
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

    // ========================================================================
    // Execution + Assertion
    // ========================================================================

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
                // Controlled script failure — task state recorded in DB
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
}
