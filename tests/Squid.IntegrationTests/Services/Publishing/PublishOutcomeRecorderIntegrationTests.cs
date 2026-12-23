using System.Text;
using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DeploymentExecution;
using Squid.Core.Services.DeploymentExecution.Lifecycle;
using Squid.Core.Services.DeploymentExecution.Script;
using Squid.Core.Services.Publishing.Outcomes;
using Squid.Message.Models.Publishing;

namespace Squid.IntegrationTests.Services.Publishing;

/// <summary>Integration tier: the handlers the real container gives a deployment, on a real task row: the recorder is among them and the row keeps every target's outcome.</summary>
public class PublishOutcomeRecorderIntegrationTests : IntegrationTestBase<PublishOutcomeRecorderIntegrationTests>
{
    public PublishOutcomeRecorderIntegrationTests() : base("PublishOutcome", "squid_it_publish_outcome")
    {
    }

    private static string Line(string verb, params (string Key, string Value)[] values) => $"##squid[{verb} {string.Join(' ', values.Select(v => $"{v.Key}=\"{Convert.ToBase64String(Encoding.UTF8.GetBytes(v.Value))}\""))}]";

    private async Task<int> InsertTaskAsync(string json)
    {
        var task = new ServerTask { Name = "Deploy", Description = "", State = "Executing", ServerTaskType = "Deploy", BusinessProcessState = "", ConcurrencyTag = "", ErrorMessage = "", JobId = "", JSON = json, DataVersion = Guid.NewGuid().ToByteArray(), QueueTime = DateTimeOffset.UtcNow };

        await Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            await repository.InsertAsync(task);
            await unitOfWork.SaveChangesAsync();
        });

        return task.Id;
    }

    private Task<string> StoredAsync(int taskId) => Run<IRepository, string>(r => r.QueryNoTracking<ServerTask>(t => t.Id == taskId).Select(t => t.JSON).SingleAsync());

    [Fact]
    public async Task TheDeploymentsHandlers_KeepTheOutcomeOfEveryTarget_WhenTheyReportAtTheSameTime()
    {
        var taskId = await InsertTaskAsync("{\"other\":true}");
        var machines = Enumerable.Range(1, 8).Select(i => new Machine { Id = i, Name = $"m{i}" }).ToList();

        await Run<IDeploymentLifecycle>(async lifecycle =>
        {
            lifecycle.Initialize(new DeploymentTaskContext { ServerTaskId = taskId, AllTargets = machines, Deployment = new Deployment { Id = 1 } });

            await Task.WhenAll(machines.Select(m => lifecycle.EmitAsync(Output(m.Name, m.Id == 3 ? Line("publishFailure", ("code", "port_mismatch"), ("detail", "3000")) : Line("publishResult", ("port", $"808{m.Id}"), ("host", "10.0.0.5"))), CancellationToken.None)));
        });

        var stored = await StoredAsync(taskId);
        var outcomes = PublishOutcomeJson.Read(stored).ToDictionary(o => o.MachineId);

        stored.ShouldContain("\"other\"");
        outcomes.Count.ShouldBe(8, "no target's outcome may be lost to another's write");
        outcomes[1].ShouldSatisfyAllConditions(o => o.Port.ShouldBe(8081), o => o.Host.ShouldBe("10.0.0.5"));
        outcomes[3].ShouldSatisfyAllConditions(o => o.FailureCode.ShouldBe(PublishFailureCodes.PortMismatch), o => o.FailureDetail.ShouldBe("3000"));
    }

    [Fact]
    public async Task OutputWithNoReport_LeavesTheTaskAlone()
    {
        var taskId = await InsertTaskAsync("{}");

        await Run<IDeploymentLifecycle>(async lifecycle =>
        {
            lifecycle.Initialize(new DeploymentTaskContext { ServerTaskId = taskId, AllTargets = [new Machine { Id = 1, Name = "m1" }], Deployment = new Deployment { Id = 1 } });

            await lifecycle.EmitAsync(Output("m1", "just a log line"), CancellationToken.None);
        });

        (await StoredAsync(taskId)).ShouldBe("{}");
    }

    private static ScriptOutputReceivedEvent Output(string machine, string line) => new(new DeploymentEventContext { StepDisplayOrder = 1, MachineName = machine, ScriptResult = new ScriptExecutionResult { Success = true, OutputStreamed = true, LogLines = [line] } });
}
