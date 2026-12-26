using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;

namespace Squid.Core.Services.Deployments.Checkpoints;

public interface IDeploymentCheckpointService : IScopedDependency
{
    Task SaveAsync(DeploymentExecutionCheckpoint checkpoint, CancellationToken ct = default);

    Task<DeploymentExecutionCheckpoint> LoadAsync(int serverTaskId, CancellationToken ct = default);

    /// <summary>
    /// Insert an empty checkpoint row (LastCompletedBatchIndex = -1, empty state)
    /// if none exists for the task — no-op when one already exists, so a resume
    /// row is never overwritten. Lets the in-flight-script ledger
    /// (<see cref="IInFlightScriptStore"/>) land tickets dispatched in the very
    /// first batch, before the first batch-boundary save creates the row.
    /// </summary>
    Task EnsureExistsAsync(int serverTaskId, int? deploymentId, CancellationToken ct = default);

    Task DeleteAsync(int serverTaskId, CancellationToken ct = default);
}

public class DeploymentCheckpointService(IRepository repository, IUnitOfWork unitOfWork, IScopedDbGate dbGate = null) : IDeploymentCheckpointService
{
    // A guided failure saves the checkpoint from a parallel step while its siblings use the same scoped DbContext, so the writes go through the gate.
    private readonly IScopedDbGate _dbGate = dbGate ?? new ScopedDbGate();

    public Task SaveAsync(DeploymentExecutionCheckpoint checkpoint, CancellationToken ct = default)
        => _dbGate.RunAsync(() => SaveGatedAsync(checkpoint, ct), ct);

    private async Task SaveGatedAsync(DeploymentExecutionCheckpoint checkpoint, CancellationToken ct)
    {
        var rowsAffected = await repository.ExecuteUpdateAsync<DeploymentExecutionCheckpoint>(
            c => c.ServerTaskId == checkpoint.ServerTaskId,
            s => s.SetProperty(c => c.LastCompletedBatchIndex, checkpoint.LastCompletedBatchIndex)
                  .SetProperty(c => c.FailureEncountered, checkpoint.FailureEncountered)
                  .SetProperty(c => c.OutputVariablesJson, checkpoint.OutputVariablesJson)
                  .SetProperty(c => c.BatchStatesJson, checkpoint.BatchStatesJson ?? "{}")
                  // InFlightScriptsJson is intentionally NOT set here: it is owned
                  // by IInFlightScriptStore, which records/clears tickets at script
                  // dispatch/completion time (out of band with batch-boundary saves).
                  // Overwriting it on every batch save would wipe in-flight tickets
                  // dispatched mid-batch, defeating resume-by-ticket.
                  .SetProperty(c => c.LastModifiedDate, DateTimeOffset.UtcNow),
            ct).ConfigureAwait(false);

        if (rowsAffected > 0) return;

        await repository.InsertAsync(checkpoint, ct).ConfigureAwait(false);
        await unitOfWork.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    public async Task<DeploymentExecutionCheckpoint> LoadAsync(int serverTaskId, CancellationToken ct = default)
    {
        return await repository.QueryNoTracking<DeploymentExecutionCheckpoint>(c => c.ServerTaskId == serverTaskId).FirstOrDefaultAsync(ct).ConfigureAwait(false);
    }

    public Task EnsureExistsAsync(int serverTaskId, int? deploymentId, CancellationToken ct = default)
        => _dbGate.RunAsync(() => EnsureExistsGatedAsync(serverTaskId, deploymentId, ct), ct);

    private async Task EnsureExistsGatedAsync(int serverTaskId, int? deploymentId, CancellationToken ct)
    {
        var exists = await repository.QueryNoTracking<DeploymentExecutionCheckpoint>(c => c.ServerTaskId == serverTaskId)
            .AnyAsync(ct).ConfigureAwait(false);

        if (exists) return;

        await repository.InsertAsync(new DeploymentExecutionCheckpoint
        {
            ServerTaskId = serverTaskId,
            DeploymentId = deploymentId,
            LastCompletedBatchIndex = -1,
            FailureEncountered = false,
            OutputVariablesJson = "[]",
            BatchStatesJson = "{}",
            InFlightScriptsJson = "[]"   // array shape — matches what InFlightScriptMap emits
        }, ct).ConfigureAwait(false);

        await unitOfWork.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    public async Task DeleteAsync(int serverTaskId, CancellationToken ct = default)
    {
        await repository.ExecuteDeleteAsync<DeploymentExecutionCheckpoint>(c => c.ServerTaskId == serverTaskId, ct).ConfigureAwait(false);
    }
}
