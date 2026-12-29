using System.Data;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Common;
using Squid.Core.Services.DeploymentExecution.Handlers;
using Squid.Core.Services.Deployments.Runbooks.Exceptions;
using Squid.Core.Services.Deployments.Snapshots;
using Squid.Message.Models.Deployments.Runbook;
using Squid.Message.Models.Deployments.Snapshots;

namespace Squid.Core.Services.Deployments.Runbooks;

public interface IRunbookPublicationDataProvider : IScopedDependency
{
    Task<RunbookPublishedSnapshotDto> PublishAsync(int id, int projectId, int spaceId, int publishedBy, CancellationToken ct);

    Task<RunbookPublishedSnapshotDto> GetPublishedAsync(int runbookId, int snapshotId, CancellationToken ct);

    Task<RunbookPublishedSnapshotData> GetPublishedDataAsync(int runbookId, int snapshotId, CancellationToken ct);
}

public sealed record RunbookPublishedSnapshotData(
    RunbookPublishedSnapshotDto Snapshot,
    DeploymentProcessSnapshotDataDto Process);

public interface IRunbookPublicationWriteObserver
{
    Task AfterSnapshotSavedBeforePointerUpdateAsync(
        int runbookId, int snapshotId, CancellationToken cancellationToken = default);
}

public sealed class RunbookPublicationDataProvider(
    IRepository repository,
    IUnitOfWork unitOfWork,
    IGenericDataProvider genericDataProvider,
    IDeploymentSnapshotService snapshotService,
    IActionHandlerRegistry actionHandlerRegistry = null,
    IRunbookPublicationWriteObserver writeObserver = null) : IRunbookPublicationDataProvider
{
    public async Task<RunbookPublishedSnapshotDto> PublishAsync(
        int id, int projectId, int spaceId, int publishedBy, CancellationToken ct)
    {
        try
        {
            // Capture reads multiple process tables. Use one consistent database view
            // and let a conflicting write to the Runbook invalidate the publication.
            return await genericDataProvider.ExecuteInTransactionAsync(async token =>
            {
                var runbook = await repository.Query<Runbook>(
                        r => r.Id == id && r.ProjectId == projectId && r.SpaceId == spaceId)
                    .SingleOrDefaultAsync(token).ConfigureAwait(false)
                    ?? throw new RunbookEntityNotFoundException("Runbook", id);

                var draft = await snapshotService.CaptureRunbookDraftAsync(runbook, token).ConfigureAwait(false);
                RunbookPublicationValidator.EnsureSupported(draft, actionHandlerRegistry);

                var version = (await repository.QueryNoTracking<RunbookSnapshot>(s => s.RunbookId == runbook.Id)
                    .Select(s => (int?)s.Version)
                    .MaxAsync(token)
                    .ConfigureAwait(false) ?? 0) + 1;
                var blob = UtilService.BuildSnapshotBlob(draft);
                var snapshot = new RunbookSnapshot
                {
                    RunbookId = runbook.Id,
                    Version = version,
                    PublishedAt = DateTimeOffset.UtcNow,
                    PublishedBy = publishedBy,
                    SnapshotData = blob.CompressedData,
                    ContentHash = blob.ContentHash,
                    CompressionType = "GZIP",
                    UncompressedSize = blob.UncompressedSize
                };
                await repository.InsertAsync(snapshot, token).ConfigureAwait(false);
                await unitOfWork.SaveChangesAsync(token).ConfigureAwait(false);
                if (writeObserver != null)
                {
                    await writeObserver.AfterSnapshotSavedBeforePointerUpdateAsync(runbook.Id, snapshot.Id, token)
                        .ConfigureAwait(false);
                }

                runbook.PublishedSnapshotId = snapshot.Id;

                return new RunbookPublishedSnapshotDto
                {
                    Id = snapshot.Id,
                    RunbookId = snapshot.RunbookId,
                    Version = snapshot.Version,
                    PublishedAt = snapshot.PublishedAt,
                    PublishedBy = snapshot.PublishedBy
                };
            }, IsolationLevel.RepeatableRead, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (RunbookDbExceptionMapper.IsPublicationRace(ex))
        {
            throw new RunbookConflictException(
                "runbook.publish_conflict", "The Runbook changed while publishing. Refresh and try again.");
        }
    }

    public Task<RunbookPublishedSnapshotDto> GetPublishedAsync(int runbookId, int snapshotId, CancellationToken ct) =>
        repository.QueryNoTracking<RunbookSnapshot>(s => s.RunbookId == runbookId && s.Id == snapshotId)
            .Select(s => new RunbookPublishedSnapshotDto
            {
                Id = s.Id,
                RunbookId = s.RunbookId,
                Version = s.Version,
                PublishedAt = s.PublishedAt,
                PublishedBy = s.PublishedBy
            })
            .SingleOrDefaultAsync(ct);

    public async Task<RunbookPublishedSnapshotData> GetPublishedDataAsync(
        int runbookId,
        int snapshotId,
        CancellationToken ct)
    {
        var snapshot = await repository.QueryNoTracking<RunbookSnapshot>(
                s => s.RunbookId == runbookId && s.Id == snapshotId)
            .SingleOrDefaultAsync(ct)
            .ConfigureAwait(false);

        if (snapshot == null)
            return null;

        return new RunbookPublishedSnapshotData(
            new RunbookPublishedSnapshotDto
            {
                Id = snapshot.Id,
                RunbookId = snapshot.RunbookId,
                Version = snapshot.Version,
                PublishedAt = snapshot.PublishedAt,
                PublishedBy = snapshot.PublishedBy
            },
            UtilService.DecompressFromGzip<DeploymentProcessSnapshotDataDto>(snapshot.SnapshotData));
    }
}
