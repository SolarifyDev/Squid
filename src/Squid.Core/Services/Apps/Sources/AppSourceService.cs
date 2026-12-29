using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;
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
    // One query: the app's page asks for it every time.
    public Task<AppSourceDto> FindAsync(int projectId, CancellationToken ct)
    {
        var sources = from s in repository.QueryNoTracking<AppSource>(s => s.ProjectId == projectId)
                      join u in repository.QueryNoTracking<UserAccount>() on s.UserId equals u.Id into users
                      from u in users.DefaultIfEmpty()
                      select new AppSourceDto
                      {
                          Address = s.Address,
                          HasAccessToken = s.ProtectedAccessToken != null,
                          AccessTokenGivenBy = s.ProtectedAccessToken == null ? null : string.IsNullOrEmpty(u.DisplayName) ? u.UserName : u.DisplayName,
                          AccessTokenDate = s.AccessTokenDate,
                          AccessTokenRefusedDate = s.AccessTokenRefusedDate
                      };

        return sources.FirstOrDefaultAsync(ct);
    }

    public async Task RemoveAccessTokenAsync(RemoveAppAccessTokenCommand command, CancellationToken ct)
    {
        var app = await apps.FindAppAsync(command.SpaceId.GetValueOrDefault(), command.ProjectId, ct).ConfigureAwait(false) ?? throw new DeploymentEntityNotFoundException("App", command.ProjectId);

        if (!await store.RemoveTokenAsync(app.SpaceId, app.Id, ct).ConfigureAwait(false)) return;

        await KeepTraceAsync(app.SpaceId, app.Id, AppSourceTokenChange.Dropped, currentUser.Id.GetValueOrDefault(), ct).ConfigureAwait(false);
    }

    public async Task KeepTraceAsync(int spaceId, int projectId, AppSourceTokenChange change, int userId, CancellationToken ct)
    {
        if (change is AppSourceTokenChange.None or AppSourceTokenChange.NotKept) return;

        var app = await apps.FindAppAsync(spaceId, projectId, ct).ConfigureAwait(false);

        if (app == null) return;

        var source = await repository.QueryNoTracking<AppSource>(s => s.ProjectId == projectId).Select(s => s.Repository).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        var person = await repository.QueryNoTracking<UserAccount>(u => u.Id == userId).Select(u => string.IsNullOrEmpty(u.DisplayName) ? u.UserName : u.DisplayName).FirstOrDefaultAsync(ct).ConfigureAwait(false) ?? $"user {userId}";
        var said = change == AppSourceTokenChange.Remembered ? $"access for {source} given by {person}" : $"access removed by {person}";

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
