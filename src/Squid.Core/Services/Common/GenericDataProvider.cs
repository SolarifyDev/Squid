using Microsoft.EntityFrameworkCore.Storage;
using Squid.Core.Persistence.Db;

namespace Squid.Core.Services.Common;

public interface IGenericDataProvider : IScopedDependency
{
    Task<T> ExecuteInTransactionAsync<T>(Func<CancellationToken, Task<T>> action, CancellationToken cancellationToken = default);

    Task<T> ExecuteInTransactionAsync<T>(Func<CancellationToken, Task<T>> action, System.Data.IsolationLevel isolationLevel, CancellationToken cancellationToken = default)
        => ExecuteInTransactionAsync(action, cancellationToken);
    
    Task ExecuteInTransactionAsync(Func<CancellationToken, Task> action, CancellationToken cancellationToken = default);

    Task<T> ExecuteInTransactionAsync<T>(
        Func<CancellationToken, Task<T>> action,
        Func<CancellationToken, Task> beforeSave,
        CancellationToken cancellationToken = default)
        => ExecuteInTransactionAsync(async ct =>
        {
            var result = await action(ct).ConfigureAwait(false);
            await beforeSave(ct).ConfigureAwait(false);
            return result;
        }, cancellationToken);
}

public class GenericDataProvider : IGenericDataProvider
{
    private readonly IRepository _repository;
    private readonly IUnitOfWork _unitOfWork;

    public GenericDataProvider(IRepository repository, IUnitOfWork unitOfWork)
    {
        _repository = repository;
        _unitOfWork = unitOfWork;
    }

    public Task<T> ExecuteInTransactionAsync<T>(Func<CancellationToken, Task<T>> action, CancellationToken cancellationToken = default)
        => ExecuteInTransactionAsync(action, System.Data.IsolationLevel.Unspecified, cancellationToken);

    public async Task<T> ExecuteInTransactionAsync<T>(Func<CancellationToken, Task<T>> action, System.Data.IsolationLevel isolationLevel, CancellationToken cancellationToken = default)
    {
        if (_repository.Database.CurrentTransaction != null)
        {
            if (isolationLevel != System.Data.IsolationLevel.Unspecified)
                throw new InvalidOperationException(
                    $"Cannot start a nested transaction with explicit isolation level '{isolationLevel}' when a transaction is already active.");

            T nestedResult = await action(cancellationToken).ConfigureAwait(false);
            await _unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return nestedResult;
        }

        using var transaction = isolationLevel == System.Data.IsolationLevel.Unspecified
            ? await _repository.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false)
            : await _repository.Database.BeginTransactionAsync(isolationLevel, cancellationToken).ConfigureAwait(false);
        try
        {
            T result = await action(cancellationToken).ConfigureAwait(false);
            await _unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            _unitOfWork.ShouldSaveChanges = false;
            return result;
        }
        catch
        {
            _unitOfWork.ShouldSaveChanges = false;
            await RollbackQuietlyAsync(transaction).ConfigureAwait(false);
            throw;
        }
    }

    public async Task ExecuteInTransactionAsync(Func<CancellationToken, Task> action, CancellationToken cancellationToken = default)
    {
        if (_repository.Database.CurrentTransaction != null)
        {
            await action(cancellationToken).ConfigureAwait(false);
            await _unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        using var transaction = await _repository.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await action(cancellationToken).ConfigureAwait(false);
            await _unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            _unitOfWork.ShouldSaveChanges = false;
        }
        catch
        {
            _unitOfWork.ShouldSaveChanges = false;
            await RollbackQuietlyAsync(transaction).ConfigureAwait(false);
            throw;
        }
    }

    public async Task<T> ExecuteInTransactionAsync<T>(
        Func<CancellationToken, Task<T>> action,
        Func<CancellationToken, Task> beforeSave,
        CancellationToken cancellationToken = default)
    {
        if (_repository.Database.CurrentTransaction != null)
        {
            T nestedResult = await action(cancellationToken).ConfigureAwait(false);
            await beforeSave(cancellationToken).ConfigureAwait(false);
            await _unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return nestedResult;
        }

        using var transaction = await _repository.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            T result = await action(cancellationToken).ConfigureAwait(false);
            await beforeSave(cancellationToken).ConfigureAwait(false);
            await _unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            _unitOfWork.ShouldSaveChanges = false;
            return result;
        }
        catch
        {
            _unitOfWork.ShouldSaveChanges = false;
            await RollbackQuietlyAsync(transaction).ConfigureAwait(false);
            throw;
        }
    }

    // The rollback is best effort: when the commit itself failed (a connection dropped mid-commit, so the outcome on the server is unknown) the rollback
    // usually fails too, and its error must not replace the original one — callers classify that original failure (a transient one is retried).
    // Always pass CancellationToken.None so an already-cancelled caller token does not abort async rollback.
    private static async Task RollbackQuietlyAsync(IDbContextTransaction transaction)
    {
        try
        {
            await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Rolling back a failed transaction failed too; surfacing the original failure");
        }
    }
}
