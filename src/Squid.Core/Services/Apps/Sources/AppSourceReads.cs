using Squid.Core.Services.Apps.Setups;
using Squid.Core.Services.Assistant.Conversations;
using Squid.Core.Settings.Apps;

namespace Squid.Core.Services.Apps.Sources;

/// <summary>Repositories that are read inside a request. They count in the same limits as the runs that read one, in both directions and across servers.</summary>
public interface IAppSourceReads : ISingletonDependency
{
    /// <summary>Counts a read until it is ended, at most for <paramref name="within"/>. Throws <see cref="Exceptions.AppSetupFetchLimitReachedException"/>.</summary>
    Task<int> BeginAsync(int spaceId, int userId, TimeSpan within, CancellationToken ct);

    Task EndAsync(int readId);
}

public sealed class AppSourceReads(AssistantDb db, AppSetupSetting setting) : IAppSourceReads
{
    private const string DeleteOldSql = "DELETE FROM app_source_read WHERE until < now()";

    private const string InsertSql = "INSERT INTO app_source_read (space_id, user_id, until) VALUES ($1, $2, now() + make_interval(secs => $3)) RETURNING id";

    private const string DeleteSql = "DELETE FROM app_source_read WHERE id = $1";

    public async Task<int> BeginAsync(int spaceId, int userId, TimeSpan within, CancellationToken ct)
    {
        await using var connection = await db.OpenAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);

        await AppSetupStore.EnsureMayFetchAsync(connection, transaction, spaceId, userId, AppSetupLimits.Of(setting), ct).ConfigureAwait(false);
        await AssistantDb.ExecuteAsync(connection, transaction, DeleteOldSql).ConfigureAwait(false);

        var ids = await AssistantDb.QueryAsync(connection, transaction, InsertSql, [spaceId, userId, within.TotalSeconds], r => r.GetInt32(0), ct).ConfigureAwait(false);

        await transaction.CommitAsync(ct).ConfigureAwait(false);

        return ids.Single();
    }

    // Not stopped with the request: a caller that went away would keep its place until the time is over.
    public Task EndAsync(int readId) => db.ExecuteAsync(DeleteSql, [readId], CancellationToken.None);
}
