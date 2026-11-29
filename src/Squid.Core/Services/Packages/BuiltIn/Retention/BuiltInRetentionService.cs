using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Message.Commands.BuiltInPackages;
using Squid.Message.Constants;
using Squid.Message.Requests.BuiltInPackages;

namespace Squid.Core.Services.Packages.BuiltIn.Retention;

public interface IBuiltInRetentionService : IScopedDependency
{
    Task<GetBuiltInRepositoryRetentionResponseData> GetAsync(int spaceId, CancellationToken ct);

    Task<GetBuiltInRepositoryRetentionResponseData> SetAsync(SetBuiltInRepositoryRetentionCommand command, CancellationToken ct);

    /// <summary>What a run keeping <paramref name="days"/> days would delete right now. Deletes nothing.</summary>
    Task<PreviewBuiltInRepositoryRetentionResponseData> PreviewAsync(int spaceId, int days, CancellationToken ct);

    /// <summary>Applies retention to every space whose built-in feed has it turned on, and records the outcome on each feed.</summary>
    Task<EnforceBuiltInPackageRetentionResponseData> EnforceAllAsync(CancellationToken ct);
}

public sealed class BuiltInRetentionService(IBuiltInFeedLocator feeds, IBuiltInPackageRemover remover, IBuiltInPackageDeletionService deletion, IRepository repository, IUnitOfWork unitOfWork, TimeProvider time = null) : IBuiltInRetentionService
{
    private const int BatchSize = 100;

    public async Task<GetBuiltInRepositoryRetentionResponseData> GetAsync(int spaceId, CancellationToken ct)
    {
        var feed = await feeds.GetAsync(spaceId, ct).ConfigureAwait(false);

        return ToData(BuiltInRetentionProperties.Read(feed));
    }

    // The feed is loaded tracked so the SaveChanges document audit records the change like any other edit of the feed.
    public async Task<GetBuiltInRepositoryRetentionResponseData> SetAsync(SetBuiltInRepositoryRetentionCommand command, CancellationToken ct)
    {
        var feed = await feeds.GetAsync(command.SpaceId, ct).ConfigureAwait(false);
        var tracked = await repository.Query<ExternalFeed>(f => f.Id == feed.Id).FirstAsync(ct).ConfigureAwait(false);

        tracked.Properties = BuiltInRetentionProperties.Write(tracked, command.KeepForever, command.Days);

        await unitOfWork.SaveChangesAsync(ct).ConfigureAwait(false);

        return ToData(BuiltInRetentionProperties.Read(tracked));
    }

    public async Task<PreviewBuiltInRepositoryRetentionResponseData> PreviewAsync(int spaceId, int days, CancellationToken ct)
    {
        var feed = await feeds.GetAsync(spaceId, ct).ConfigureAwait(false);
        var expired = await SelectExpiredAsync(feed.Id, days, ct).ConfigureAwait(false);

        return new PreviewBuiltInRepositoryRetentionResponseData
        {
            VersionCount = expired.Count,
            SizeBytes = expired.Sum(v => v.SizeBytes),
            PackageCount = expired.Select(v => v.PackageId).Distinct(StringComparer.OrdinalIgnoreCase).Count()
        };
    }

    public async Task<EnforceBuiltInPackageRetentionResponseData> EnforceAllAsync(CancellationToken ct)
    {
        var result = new EnforceBuiltInPackageRetentionResponseData();
        var builtInFeeds = await repository.QueryNoTracking<ExternalFeed>(f => f.FeedType == BuiltInFeed.FeedType).ToListAsync(ct).ConfigureAwait(false);

        foreach (var feed in builtInFeeds)
        {
            var settings = BuiltInRetentionProperties.Read(feed);

            if (settings.KeepForever) continue;

            result.DeletedCount += await EnforceFeedAsync(feed, settings.Days!.Value, ct).ConfigureAwait(false);
            result.SpaceCount++;
        }

        return result;
    }

    // One feed failing (a store that is down, a bad row) is logged and never stops the other spaces.
    private async Task<int> EnforceFeedAsync(ExternalFeed feed, int days, CancellationToken ct)
    {
        try
        {
            var expired = await SelectExpiredAsync(feed.Id, days, ct).ConfigureAwait(false);
            var deleted = await DeleteInBatchesAsync(expired, ct).ConfigureAwait(false);

            await RecordRunAsync(feed.Id, deleted, ct).ConfigureAwait(false);

            Log.Information("Built-in package retention of space {SpaceId} kept {Days} days and deleted {Deleted} of {Expired} expired version(s)", feed.SpaceId, days, deleted, expired.Count);

            return deleted;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Error(ex, "Built-in package retention failed for space {SpaceId}", feed.SpaceId);

            return 0;
        }
    }

    // The single selection of what is expired: the preview and the run both go through it.
    private async Task<List<BuiltInVersionRow>> SelectExpiredAsync(int feedId, int days, CancellationToken ct)
    {
        var rows = await remover.ListVersionRowsAsync(feedId, ct).ConfigureAwait(false);
        var cutoff = (time ?? TimeProvider.System).GetUtcNow().AddDays(-days);

        return BuiltInRetentionSelector.SelectExpired(rows, cutoff);
    }

    private async Task<int> DeleteInBatchesAsync(List<BuiltInVersionRow> expired, CancellationToken ct)
    {
        var deleted = 0;

        foreach (var batch in expired.Chunk(BatchSize))
        {
            ct.ThrowIfCancellationRequested();

            foreach (var version in batch)
                deleted += await TryDeleteOneAsync(version, ct).ConfigureAwait(false) ? 1 : 0;
        }

        return deleted;
    }

    // A version that cannot be deleted (a failing store, a row another call removed) is logged and left for the next run.
    private async Task<bool> TryDeleteOneAsync(BuiltInVersionRow version, CancellationToken ct)
    {
        try
        {
            return await deletion.TryDeleteAsync(version.Id, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Warning(ex, "Retention could not delete version {Version} of built-in package {PackageId}", version.Version, version.PackageId);

            return false;
        }
    }

    // A jsonb merge of just the two run keys, so a person saving new settings at the same moment is never overwritten with stale ones, and a daily run adds no audit
    // event to the feed.
    private async Task RecordRunAsync(int feedId, int deleted, CancellationToken ct)
    {
        var when = (time ?? TimeProvider.System).GetUtcNow().ToString("O", CultureInfo.InvariantCulture);

        try
        {
            await repository.Database.ExecuteSqlRawAsync($$"""
                UPDATE external_feed
                SET properties = (COALESCE(NULLIF(properties, '')::jsonb, jsonb_build_object()) || jsonb_build_object('{{BuiltInRetentionProperties.LastRunDateKey}}', {0}::text, '{{BuiltInRetentionProperties.LastRunDeletedCountKey}}', {1}::text))::text
                WHERE id = {2}
                """, [when, deleted.ToString(CultureInfo.InvariantCulture), feedId], ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Warning(ex, "Built-in package retention ran for feed {FeedId} but could not record the outcome", feedId);
        }
    }

    private static GetBuiltInRepositoryRetentionResponseData ToData(BuiltInRetentionSettings settings)
    {
        return new GetBuiltInRepositoryRetentionResponseData { KeepForever = settings.KeepForever, Days = settings.Days, LastRunDate = settings.LastRunDate, LastRunDeletedCount = settings.LastRunDeletedCount };
    }
}
