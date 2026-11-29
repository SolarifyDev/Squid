using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;

namespace Squid.Core.Services.Packages.BuiltIn;

/// <summary>
/// The name a stored file is locked by. The one formula both sides use: a push that reuses the file and a delete that removes it. The store id comes first and a colon
/// ends it, so no two (store, key) pairs spell the same text.
/// </summary>
public static class BuiltInBlobLockKey
{
    public static string For(int storeId, string blobKey) => $"{storeId}:{blobKey}";
}

/// <summary>
/// Makes the push side and the delete side of one stored file mutually exclusive. Blobs are named by content, so a push that finds its file already stored reuses it
/// without writing; without this a delete could remove that file between the push's look at it and the commit of the row that points at it, leaving a row whose file
/// is gone. Both sides run their step under the lock: the push (check or write the file, insert or replace the row) and the delete (check that no row points at the
/// file any more, remove it).
/// </summary>
public interface IBuiltInBlobLock : IScopedDependency
{
    /// <summary>
    /// Runs <paramref name="work"/> holding the exclusive lock of the file, inside a database transaction that commits when it returns and is rolled back when it
    /// throws. Work done through the same database context commits with it, so a row inserted by <paramref name="work"/> is visible to the next holder of the lock.
    /// </summary>
    Task RunAsync(int storeId, string blobKey, Func<Task> work, CancellationToken ct);
}

// A transaction-scoped advisory lock: Postgres releases it when the transaction ends, so it can never outlive a request or leak through the connection pool.
public sealed class BuiltInBlobLock(IRepository repository) : IBuiltInBlobLock
{
    public async Task RunAsync(int storeId, string blobKey, Func<Task> work, CancellationToken ct)
    {
        var database = repository.Database;

        if (database.CurrentTransaction != null)
        {
            await LockAsync(storeId, blobKey, ct).ConfigureAwait(false);
            await work().ConfigureAwait(false);

            return;
        }

        await using var transaction = await database.BeginTransactionAsync(ct).ConfigureAwait(false);

        await LockAsync(storeId, blobKey, ct).ConfigureAwait(false);
        await work().ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
    }

    private Task LockAsync(int storeId, string blobKey, CancellationToken ct)
    {
        return repository.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(hashtextextended({0}, 0))", [BuiltInBlobLockKey.For(storeId, blobKey)], ct);
    }
}
