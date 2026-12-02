using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Message.Response;

namespace Squid.Core.Services.Machines;

public interface IMachinePolicyDataProvider : IScopedDependency
{
    Task<List<MachinePolicy>> GetAllAsync(CancellationToken cancellationToken = default);

    /// <summary>The policies of one space, the way <see cref="GetAllAsync"/> returns every space's.</summary>
    Task<List<MachinePolicy>> GetBySpaceAsync(int spaceId, CancellationToken cancellationToken = default);

    /// <summary>One page of the policies of <paramref name="spaceId"/> (every space's when null), in list order (name, then id), with the total count.</summary>
    Task<PagedResult<MachinePolicy>> GetPageAsync(int? spaceId, int skip, int take, CancellationToken cancellationToken = default);

    Task<MachinePolicy> GetByIdAsync(int id, CancellationToken cancellationToken = default);

    /// <summary>The default policy of the space (of the default space when it names none): the one a machine of that space gets when it names none.</summary>
    Task<MachinePolicy> GetDefaultAsync(int spaceId, CancellationToken cancellationToken = default);

    /// <summary>Adds the policy. Every policy belongs to a space: one that names none (zero or less) is added to the default space.</summary>
    Task AddAsync(MachinePolicy policy, CancellationToken cancellationToken = default);

    Task UpdateAsync(MachinePolicy policy, CancellationToken cancellationToken = default);

    Task DeleteAsync(MachinePolicy policy, CancellationToken cancellationToken = default);
}

public class MachinePolicyDataProvider(IUnitOfWork unitOfWork, IRepository repository) : IMachinePolicyDataProvider
{
    public async Task<List<MachinePolicy>> GetAllAsync(CancellationToken cancellationToken = default)
    {
        return await repository.GetAllAsync<MachinePolicy>(cancellationToken).ConfigureAwait(false);
    }

    public async Task<List<MachinePolicy>> GetBySpaceAsync(int spaceId, CancellationToken cancellationToken = default)
    {
        return await repository.Query<MachinePolicy>(p => p.SpaceId == spaceId).ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<PagedResult<MachinePolicy>> GetPageAsync(int? spaceId, int skip, int take, CancellationToken cancellationToken = default)
    {
        var query = spaceId == null ? repository.Query<MachinePolicy>() : repository.Query<MachinePolicy>(p => p.SpaceId == spaceId.Value);

        var totalCount = await query.CountAsync(cancellationToken).ConfigureAwait(false);
        var items = await query.OrderBy(p => p.Name).ThenBy(p => p.Id).Skip(skip).Take(take).ToListAsync(cancellationToken).ConfigureAwait(false);

        return new PagedResult<MachinePolicy> { Items = items, TotalCount = totalCount };
    }

    public async Task<MachinePolicy> GetByIdAsync(int id, CancellationToken cancellationToken = default)
    {
        return await repository.FirstOrDefaultAsync<MachinePolicy>(p => p.Id == id, cancellationToken).ConfigureAwait(false);
    }

    public async Task<MachinePolicy> GetDefaultAsync(int spaceId, CancellationToken cancellationToken = default)
    {
        var owningSpaceId = await OwningSpaceIdAsync(spaceId, cancellationToken).ConfigureAwait(false);

        return await repository.Query<MachinePolicy>(p => p.SpaceId == owningSpaceId && p.IsDefault).OrderBy(p => p.Id).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task AddAsync(MachinePolicy policy, CancellationToken cancellationToken = default)
    {
        policy.SpaceId = await OwningSpaceIdAsync(policy.SpaceId, cancellationToken).ConfigureAwait(false);

        await repository.InsertAsync(policy, cancellationToken).ConfigureAwait(false);
        await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task UpdateAsync(MachinePolicy policy, CancellationToken cancellationToken = default)
    {
        await repository.UpdateAsync(policy, cancellationToken).ConfigureAwait(false);
        await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task DeleteAsync(MachinePolicy policy, CancellationToken cancellationToken = default)
    {
        await repository.DeleteAsync(policy, cancellationToken).ConfigureAwait(false);
        await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    // Every policy belongs to a space: naming none (zero or less) means the default space.
    private async Task<int> OwningSpaceIdAsync(int spaceId, CancellationToken cancellationToken) => spaceId > 0 ? spaceId : await DefaultSpaceIdAsync(cancellationToken).ConfigureAwait(false);

    private async Task<int> DefaultSpaceIdAsync(CancellationToken cancellationToken) => await repository.QueryNoTracking<Space>(s => s.IsDefault).OrderBy(s => s.Id).Select(s => s.Id).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
}
