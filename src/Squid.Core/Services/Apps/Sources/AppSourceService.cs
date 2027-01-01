using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Apps;
using Squid.Core.Services.DeploymentExecution.Exceptions;
using Squid.Core.Services.Events;
using Squid.Core.Services.Identity;
using Squid.Message.Commands.Apps;
using Squid.Message.Enums.Events;
using Squid.Message.Models.Apps;
using Squid.Message.Models.Events;

namespace Squid.Core.Services.Apps.Sources;

public interface IAppSourceService : IScopedDependency
{
    /// <summary>What may be said about the repository of an app; null when it has none.</summary>
    Task<AppSourceDto> FindAsync(int projectId, CancellationToken ct);

    Task RemoveAccessTokenAsync(RemoveAppAccessTokenCommand command, CancellationToken ct);

    /// <summary>Puts what became of the token into the app's history: that there is one, for which repository and by whom, never the token.</summary>
    Task KeepTraceAsync(int spaceId, int projectId, AppSourceTokenChange change, int userId, CancellationToken ct);
}

public sealed class AppSourceService(IRepository repository, IUnitOfWork unitOfWork, IAppSourceStore store, IAppPlacementDataProvider apps, IEventService events, ICurrentUser currentUser) : IAppSourceService
{
    public Task<AppSourceDto> FindAsync(int projectId, CancellationToken ct) => repository.QueryNoTracking<AppSource>(s => s.ProjectId == projectId)
        .Select(s => new AppSourceDto { Address = s.Address, HasAccessToken = s.ProtectedAccessToken != null, AccessTokenDate = s.AccessTokenDate, AccessTokenRefusedDate = s.AccessTokenRefusedDate })
        .FirstOrDefaultAsync(ct);

    public async Task RemoveAccessTokenAsync(RemoveAppAccessTokenCommand command, CancellationToken ct)
    {
        var app = await apps.FindAppAsync(command.SpaceId.GetValueOrDefault(), command.ProjectId, ct).ConfigureAwait(false) ?? throw new DeploymentEntityNotFoundException("App", command.ProjectId);

        if (!await store.RemoveTokenAsync(app.SpaceId, app.Id, ct).ConfigureAwait(false)) return;

        await KeepTraceAsync(app.SpaceId, app.Id, AppSourceTokenChange.Dropped, currentUser.Id.GetValueOrDefault(), ct).ConfigureAwait(false);
    }

    public async Task KeepTraceAsync(int spaceId, int projectId, AppSourceTokenChange change, int userId, CancellationToken ct)
    {
        if (change == AppSourceTokenChange.None) return;

        var app = await apps.FindAppAsync(spaceId, projectId, ct).ConfigureAwait(false);

        if (app == null) return;

        var source = await repository.QueryNoTracking<AppSource>(s => s.ProjectId == projectId).Select(s => s.Repository).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        var said = change == AppSourceTokenChange.Remembered ? $"access for {source} given by user {userId}" : $"access removed by user {userId}";

        await events.RecordAsync(new RecordEventRequest
        {
            Category = EventCategory.DocumentModified,
            SpaceId = app.SpaceId,
            ProjectId = app.Id,
            DocumentId = app.Id,
            References = new DocumentEventReferences { DocumentType = "Project", Name = app.Name, DocumentId = app.Id, Changes = [new DocumentFieldChange { Field = "PrivateRepository", NewValue = said }] }
        }, ct).ConfigureAwait(false);
        await unitOfWork.SaveChangesAsync(ct).ConfigureAwait(false);
    }
}
