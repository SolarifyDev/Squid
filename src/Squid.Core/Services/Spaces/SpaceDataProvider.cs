using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Message.Response;

namespace Squid.Core.Services.Spaces;

public interface ISpaceDataProvider : IScopedDependency
{
    Task<Space> GetByIdAsync(int id, CancellationToken ct = default);
    Task<List<Space>> GetAllAsync(CancellationToken ct = default);
    Task<PagedResult<Space>> GetPageAsync(int skip, int take, CancellationToken ct = default);
    Task AddAsync(Space space, bool forceSave = true, CancellationToken ct = default);
    Task UpdateAsync(Space space, bool forceSave = true, CancellationToken ct = default);
    Task DeleteAsync(Space space, bool forceSave = true, CancellationToken ct = default);

    /// <summary>Deletes the space and runs <paramref name="alsoInTransaction"/> with the database transaction the delete runs in; both commit together, and a failure of either rolls both back.</summary>
    Task DeleteWithAsync(Space space, Func<DbTransaction, CancellationToken, Task> alsoInTransaction, CancellationToken ct = default);
}

public class SpaceDataProvider(IUnitOfWork unitOfWork, IRepository repository) : ISpaceDataProvider
{
    public async Task<Space> GetByIdAsync(int id, CancellationToken ct = default)
    {
        return await repository.GetByIdAsync<Space>(id, ct).ConfigureAwait(false);
    }

    public async Task<List<Space>> GetAllAsync(CancellationToken ct = default)
    {
        return await repository.Query<Space>().ToListAsync(ct).ConfigureAwait(false);
    }

    public async Task<PagedResult<Space>> GetPageAsync(int skip, int take, CancellationToken ct = default)
    {
        var query = repository.Query<Space>();

        var totalCount = await query.CountAsync(ct).ConfigureAwait(false);
        var items = await query.OrderBy(s => s.Id).Skip(skip).Take(take).ToListAsync(ct).ConfigureAwait(false);

        return new PagedResult<Space> { Items = items, TotalCount = totalCount };
    }

    public async Task AddAsync(Space space, bool forceSave = true, CancellationToken ct = default)
    {
        await repository.InsertAsync(space, ct).ConfigureAwait(false);

        if (forceSave) await unitOfWork.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    public async Task UpdateAsync(Space space, bool forceSave = true, CancellationToken ct = default)
    {
        await repository.UpdateAsync(space, ct).ConfigureAwait(false);

        if (forceSave) await unitOfWork.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    public async Task DeleteAsync(Space space, bool forceSave = true, CancellationToken ct = default)
    {
        await repository.DeleteAsync(space, ct).ConfigureAwait(false);

        if (forceSave) await unitOfWork.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    public async Task DeleteWithAsync(Space space, Func<DbTransaction, CancellationToken, Task> alsoInTransaction, CancellationToken ct = default)
    {
        var existingTransaction = repository.Database.CurrentTransaction;
        if (existingTransaction != null)
        {
            await repository.DeleteAsync(space, ct).ConfigureAwait(false);
            await unitOfWork.SaveChangesAsync(ct).ConfigureAwait(false);
            await alsoInTransaction(existingTransaction.GetDbTransaction(), ct).ConfigureAwait(false);
            return;
        }

        await using var transaction = await repository.Database.BeginTransactionAsync(ct).ConfigureAwait(false);

        try
        {
            await repository.DeleteAsync(space, ct).ConfigureAwait(false);
            await unitOfWork.SaveChangesAsync(ct).ConfigureAwait(false);
            await alsoInTransaction(transaction.GetDbTransaction(), ct).ConfigureAwait(false);
            await transaction.CommitAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            repository.ClearChangeTracker();
            throw;
        }
    }
}
