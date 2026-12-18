using System.Runtime.ExceptionServices;
using Mediator.Net.Pipeline;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DeploymentExecution.Exceptions;
using Squid.Core.Services.Deployments.Process;
using Squid.Message.Commands.Deployments.Process.Step;
using Squid.Message.Contracts;

namespace Squid.Core.Middlewares.ProcessContext;

/// <summary>
/// Enforces process-kind and Runbook ownership consistency before idempotency reservation
/// and dry-run/plan preview interception, so cross-context requests (e.g. a RunbookEdit-only
/// caller targeting a project deployment step via Plan preview, or a ProcessEdit-only caller
/// targeting a Runbook draft step) are rejected before DryRun halts the pipeline.
/// </summary>
public sealed class ProcessContextSpecification<TContext>(
    IProcessContextGuard processContextGuard,
    IRepository repository) : IPipeSpecification<TContext>
    where TContext : IContext<IMessage>
{
    public bool ShouldExecute(TContext context, CancellationToken cancellationToken)
        => context.Message is ICommand and IRunbookProcessScoped;

    public async Task BeforeExecute(TContext context, CancellationToken cancellationToken)
    {
        switch (context.Message)
        {
            case CreateDeploymentStepCommand cmd:
                if (cmd.ProcessId <= 0)
                    throw new ProcessContextMismatchException("A positive ProcessId is required.");

                await ValidateWriteAsync(cmd.ProcessId, cmd.SpaceId, cmd.ProjectId, cmd.RunbookId, cancellationToken).ConfigureAwait(false);
                break;

            case ReorderDeploymentStepsCommand cmd:
                if (cmd.ProcessId <= 0)
                    throw new ProcessContextMismatchException("A positive ProcessId is required.");

                await ValidateWriteAsync(cmd.ProcessId, cmd.SpaceId, cmd.ProjectId, cmd.RunbookId, cancellationToken).ConfigureAwait(false);
                break;

            case UpdateDeploymentStepOrderCommand cmd:
                if (cmd.ProcessId <= 0)
                    throw new ProcessContextMismatchException("A positive ProcessId is required.");

                await ValidateWriteAsync(cmd.ProcessId, cmd.SpaceId, null, cmd.RunbookId, cancellationToken).ConfigureAwait(false);
                break;

            case UpdateDeploymentStepCommand cmd:
                await ValidateUpdateStepAsync(cmd, cancellationToken).ConfigureAwait(false);
                break;

            case DeleteDeploymentStepCommand cmd:
                await ValidateDeleteStepsAsync(cmd, cancellationToken).ConfigureAwait(false);
                break;
        }
    }

    private async Task ValidateUpdateStepAsync(UpdateDeploymentStepCommand cmd, CancellationToken ct)
    {
        if (cmd.ProcessId is <= 0)
            throw new ProcessContextMismatchException("A positive ProcessId is required.");

        if (cmd.ProcessId is > 0)
            await ValidateWriteAsync(cmd.ProcessId.Value, cmd.SpaceId, cmd.ProjectId, cmd.RunbookId, ct).ConfigureAwait(false);

        if (cmd.Id <= 0) return;

        var stepProcessId = await repository.QueryNoTracking<DeploymentStep>(s => s.Id == cmd.Id)
            .Select(s => (int?)s.ProcessId)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

        if (!stepProcessId.HasValue) return;

        if (cmd.ProcessId is > 0 && stepProcessId.Value != cmd.ProcessId.Value)
            throw new DeploymentEntityNotFoundException("DeploymentStep", cmd.Id);

        if (!cmd.ProcessId.HasValue)
            await ValidateWriteAsync(stepProcessId.Value, cmd.SpaceId, cmd.ProjectId, cmd.RunbookId, ct).ConfigureAwait(false);
    }

    private async Task ValidateDeleteStepsAsync(DeleteDeploymentStepCommand cmd, CancellationToken ct)
    {
        if (cmd.ProcessId is <= 0)
            throw new ProcessContextMismatchException("A positive ProcessId is required.");

        if (cmd.ProcessId is > 0)
            await ValidateWriteAsync(cmd.ProcessId.Value, cmd.SpaceId, cmd.ProjectId, cmd.RunbookId, ct).ConfigureAwait(false);

        var ids = cmd.Ids?.Where(id => id > 0).Distinct().ToList();
        if (ids == null || ids.Count == 0) return;

        var steps = await repository.QueryNoTracking<DeploymentStep>(s => ids.Contains(s.Id))
            .Select(s => new { s.Id, s.ProcessId })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        if (cmd.ProcessId is > 0)
        {
            var mismatched = steps.FirstOrDefault(s => s.ProcessId != cmd.ProcessId.Value);
            if (mismatched != null)
            {
                if (cmd.RunbookId.HasValue)
                    throw new ProcessContextMismatchException("The submitted deployment step does not belong to the requested process.");

                throw new DeploymentEntityNotFoundException("DeploymentStep", mismatched.Id);
            }

            return;
        }

        foreach (var processId in steps.Select(s => s.ProcessId).Distinct())
            await ValidateWriteAsync(processId, cmd.SpaceId, cmd.ProjectId, cmd.RunbookId, ct).ConfigureAwait(false);
    }

    private Task ValidateWriteAsync(int processId, int? spaceId, int? projectId, int? runbookId, CancellationToken ct)
        => processContextGuard.ResolveForWriteAsync(
            new ProcessContextRequest(processId, spaceId is > 0 ? spaceId : null, projectId, runbookId),
            ct);

    public Task Execute(TContext context, CancellationToken cancellationToken) => Task.CompletedTask;

    public Task AfterExecute(TContext context, CancellationToken cancellationToken) => Task.CompletedTask;

    public Task OnException(Exception ex, TContext context)
    {
        ExceptionDispatchInfo.Capture(ex).Throw();
        return Task.CompletedTask;
    }
}
