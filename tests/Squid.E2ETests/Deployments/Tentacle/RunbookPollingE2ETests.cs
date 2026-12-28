using System.Linq.Expressions;
using System.Net;
using Autofac;
using Mediator.Net;
using Microsoft.AspNetCore.Http;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DeploymentExecution.Runbooks;
using Squid.Core.Services.Deployments.Runbooks;
using Squid.Core.Services.Deployments.ServerTask;
using Squid.Core.Services.Jobs;
using Squid.E2ETests.Infrastructure;
using Squid.IntegrationTests.Base;
using Squid.IntegrationTests.Helpers;
using Squid.Message.Commands.Deployments.Runbook;
using Squid.Message.Constants;
using Squid.Message.Models.Deployments.Runbook;
using Squid.Message.Requests.Deployments.Runbook;
using Shouldly;
using Xunit;

namespace Squid.E2ETests.Deployments.Tentacle;

public sealed class RunbookPollingE2EFixture : TentaclePollingE2EFixture<RunbookPollingE2ETests>
{
    protected override string StubReportedOs => AgentOperatingSystems.Linux;
}

[Trait("Category", "E2E")]
public class RunbookPollingE2ETests
    : IClassFixture<RunbookPollingE2EFixture>
{
    private readonly RunbookPollingE2EFixture _fixture;

    public RunbookPollingE2ETests(RunbookPollingE2EFixture fixture)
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
}
