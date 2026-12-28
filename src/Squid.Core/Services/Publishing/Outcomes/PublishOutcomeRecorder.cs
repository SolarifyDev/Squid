using Squid.Core.Persistence.Db;
using Squid.Core.Services.DeploymentExecution.Lifecycle;
using Squid.Core.Services.DeploymentExecution.Script.ServiceMessages;
using Squid.Core.Services.LiveEvents;
using Squid.Message.Models.Publishing;
using ServerTaskEntity = Squid.Core.Persistence.Entities.Deployments.ServerTask;

namespace Squid.Core.Services.Publishing.Outcomes;

/// <summary>
/// Keeps what a recipe's script reported (<see cref="PublishOutcomeMessages"/>) with the deployment's task, as soon as the script ends: before the task gets its final
/// state, so whoever sees the state sees the outcome too. It writes in its own scope, like the audit handler, and only the one column. Targets run in parallel in this
/// one process, so their writes take turns.
/// </summary>
public sealed class PublishOutcomeRecorder(ILifetimeScope lifetimeScope, IServiceMessageParser parser, ILiveSignal live = null) : DeploymentLifecycleHandlerBase
{
    private readonly SemaphoreSlim _turn = new(1, 1);

    protected override async Task OnScriptOutputReceivedAsync(DeploymentEventContext ctx, CancellationToken ct)
    {
        var outcome = PublishOutcomeMessages.Read(parser, ctx.ScriptResult?.LinesToRead);
        var machine = Ctx.AllTargets.FirstOrDefault(m => m.Name == ctx.MachineName);

        if (outcome == null || machine == null) return;

        outcome.MachineId = machine.Id;

        await _turn.WaitAsync(ct).ConfigureAwait(false);

        try
        {
            await SaveAsync(outcome, ct).ConfigureAwait(false);
        }
        finally
        {
            _turn.Release();
        }
    }

    private async Task SaveAsync(PublishOutcome outcome, CancellationToken ct)
    {
        await using var scope = lifetimeScope.BeginLifetimeScope();

        var repository = scope.Resolve<IRepository>();
        var taskId = Ctx.ServerTaskId;
        var stored = await repository.QueryNoTracking<ServerTaskEntity>(t => t.Id == taskId).Select(t => t.JSON).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        var json = PublishOutcomeJson.With(stored, outcome);

        await repository.ExecuteUpdateAsync<ServerTaskEntity>(t => t.Id == taskId, s => s.SetProperty(t => t.JSON, json), ct).ConfigureAwait(false);

        live?.Changed(LiveTopic.ServerTask(taskId));
    }
}
