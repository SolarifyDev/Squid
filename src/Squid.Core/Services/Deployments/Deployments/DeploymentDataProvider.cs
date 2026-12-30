using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DeploymentExecution.Exceptions;
using Squid.Core.Services.Deployments.ServerTask;
using TaskEntity = Squid.Core.Persistence.Entities.Deployments.ServerTask;

namespace Squid.Core.Services.Deployments.Deployments;

public interface IDeploymentDataProvider : IScopedDependency
{
    bool HasActiveTransaction { get; }

    Task<Deployment> GetDeploymentByIdAsync(int deploymentId, CancellationToken cancellationToken = default);

    Task<Deployment> GetDeploymentByTaskIdAsync(int taskId, CancellationToken cancellationToken = default);

    Task UpdateDeploymentAsync(Deployment deployment, bool forceSave = true, CancellationToken cancellationToken = default);

    Task SetDeployedToMachineIdsAsync(int deploymentId, string deployedToMachineIdsJson, CancellationToken cancellationToken = default);

    Task AddDeploymentWithTaskAsync(Deployment deployment, TaskEntity task, CancellationToken cancellationToken = default);

    Task DeleteDeploymentsAsync(List<int> deploymentIds, CancellationToken cancellationToken = default);
}

public class DeploymentDataProvider(IRepository repository, IUnitOfWork unitOfWork, IServerTaskDataProvider serverTasks) : IDeploymentDataProvider
{
    public bool HasActiveTransaction
    {
        get { return repository.Database.CurrentTransaction != null; }
    }

    public async Task<Deployment> GetDeploymentByIdAsync(int deploymentId, CancellationToken cancellationToken = default)
    {
        return await repository.GetByIdAsync<Deployment>(deploymentId, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    public async Task<Deployment> GetDeploymentByTaskIdAsync(int taskId, CancellationToken cancellationToken = default)
    {
        return await repository.QueryNoTracking<Deployment>(d => d.TaskId == taskId)
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task UpdateDeploymentAsync(Deployment deployment, bool forceSave = true, CancellationToken cancellationToken = default)
    {
        await repository.UpdateAsync(deployment, cancellationToken).ConfigureAwait(false);

        if (forceSave)
        {
            await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    public Task SetDeployedToMachineIdsAsync(int deploymentId, string deployedToMachineIdsJson, CancellationToken cancellationToken = default)
    {
        return repository.ExecuteUpdateAsync<Deployment>(
            d => d.Id == deploymentId,
            s => s.SetProperty(d => d.DeployedToMachineIds, deployedToMachineIdsJson),
            cancellationToken);
    }

    public async Task AddDeploymentWithTaskAsync(Deployment deployment, TaskEntity task, CancellationToken cancellationToken = default)
    {
        await using var transaction = repository.Database.CurrentTransaction == null
            ? await repository.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false)
            : null;

        // Share the release with other deployments, but exclude DeleteReleaseAsync's FOR UPDATE until both writes commit.
        var locked = await repository.SqlQueryRawAsync<int>("SELECT 1 FROM release WHERE id = {0} FOR SHARE", deployment.ReleaseId).ConfigureAwait(false);
        if (locked.Count == 0)
            throw new DeploymentEntityNotFoundException("Release", deployment.ReleaseId);

        await serverTasks.AddServerTaskAsync(task, cancellationToken: cancellationToken).ConfigureAwait(false);
        deployment.TaskId = task.Id;
        await repository.InsertAsync(deployment, cancellationToken).ConfigureAwait(false);
        await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        if (transaction != null)
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task DeleteDeploymentsAsync(List<int> deploymentIds, CancellationToken cancellationToken = default)
    {
        if (deploymentIds == null || deploymentIds.Count == 0) return;

        var deployments = await repository.Query<Deployment>(d => deploymentIds.Contains(d.Id))
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        await repository.DeleteAllAsync(deployments, cancellationToken).ConfigureAwait(false);
        await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }
}
