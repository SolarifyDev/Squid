using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;

namespace Squid.Core.Services.Deployments.Deployments;

public interface IDeploymentDataProvider : IScopedDependency
{
    bool HasActiveTransaction { get; }

    Task<Deployment> GetDeploymentByIdAsync(int deploymentId, CancellationToken cancellationToken = default);

    Task<Deployment> GetDeploymentByTaskIdAsync(int taskId, CancellationToken cancellationToken = default);

    Task UpdateDeploymentAsync(Deployment deployment, bool forceSave = true, CancellationToken cancellationToken = default);

    Task SetDeployedToMachineIdsAsync(int deploymentId, string deployedToMachineIdsJson, CancellationToken cancellationToken = default);

    Task AddDeploymentAsync(Deployment deployment, bool forceSave = true, CancellationToken cancellationToken = default);

    Task DeleteDeploymentsAsync(List<int> deploymentIds, CancellationToken cancellationToken = default);
}

public class DeploymentDataProvider(IRepository repository, IUnitOfWork unitOfWork) : IDeploymentDataProvider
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

    public async Task AddDeploymentAsync(Deployment deployment, bool forceSave = true, CancellationToken cancellationToken = default)
    {
        await repository.InsertAsync(deployment, cancellationToken).ConfigureAwait(false);

        if (forceSave)
        {
            await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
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
