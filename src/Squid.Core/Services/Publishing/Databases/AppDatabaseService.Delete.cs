using Squid.Core.Persistence.Entities.Apps;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DeploymentExecution.Exceptions;
using Squid.Message.Commands.Apps;
using Squid.Message.Models.Apps;
using Squid.Message.Requests;
using Squid.Message.Response;

namespace Squid.Core.Services.Publishing.Databases;

// A database whose app is deleted stays, and is deleted the same way.
public sealed partial class AppDatabaseService
{
    // Somebody whose role is for some projects cannot be told whether the others were theirs.
    public async Task<PagedResult<AppDatabaseDto>> GetOfDeletedAppsAsync(int spaceId, PagedRequest page, CancellationToken ct)
    {
        if (await scopes.RestrictsAsync<Project>(ct).ConfigureAwait(false)) return new PagedResult<AppDatabaseDto>();

        var left = await volumes.FindDatabasesOfDeletedAppsAsync(spaceId, ct).ConfigureAwait(false);

        return new PagedResult<AppDatabaseDto> { Items = await DescribeAllAsync(left.Skip(page.Skip).Take(page.Take), null, ct).ConfigureAwait(false), TotalCount = left.Count };
    }

    public async Task<AppDatabaseWorkDto> DeleteAsync(DeleteAppDatabaseCommand command, CancellationToken ct)
    {
        var volume = await FindMadeAsync(command.SpaceId.GetValueOrDefault(), command.ProjectId, command.DatabaseId, ct).ConfigureAwait(false);
        var app = await apps.FindAppAsync(volume.SpaceId, volume.ProjectId, ct).ConfigureAwait(false);

        EnsureNameIsTyped(command.AppName, app?.Name ?? volume.AppName);

        if (command.ServerIsGone)
        {
            await TakeOffTheListAsync(volume, app, ct).ConfigureAwait(false);
            return null;
        }

        await EnsureServerIsUsableAsync(volume, ct).ConfigureAwait(false);

        var work = NewWork(volume, AppDatabaseWorkKinds.Delete, currentUser.Id);

        await AddAsync(work, ct).ConfigureAwait(false);

        // The history says it before the server is asked.
        await TellHistoryAsync(volume, app?.Name ?? volume.AppName, "being deleted with its backups", ct).ConfigureAwait(false);

        return await QueueAndDescribeAsync(volume, app, work, ct).ConfigureAwait(false);
    }

    public async Task ForgetAsync(ForgetAppDatabaseCommand command, CancellationToken ct)
    {
        var app = await FindAppAsync(command.SpaceId.GetValueOrDefault(), command.ProjectId, ct).ConfigureAwait(false);
        var volume = await FindMadeAsync(app.SpaceId, command.ProjectId, command.DatabaseId, ct).ConfigureAwait(false);

        if (await volumes.ForgetDatabaseAsync(command.ProjectId, volume.Id, ct).ConfigureAwait(false)) await TellHistoryAsync(volume, app.Name, "said to be lost", ct).ConfigureAwait(false);
    }

    // Nobody waits for it any more, so the history has to say how it ended, whatever else is stopped now.
    private async Task EndDeletionAsync(AppDatabaseWork work, DatabaseWorkResult answer)
    {
        if (await volumes.FindAsync(work.VolumeId, CancellationToken.None).ConfigureAwait(false) is not { } volume) return;

        var app = await apps.FindAppAsync(volume.SpaceId, volume.ProjectId, CancellationToken.None).ConfigureAwait(false);

        if (answer.Code == null) await RemoveAsync(volume, CancellationToken.None).ConfigureAwait(false);

        await TellHistoryAsync(volume, app?.Name ?? volume.AppName, OutcomeOf(answer), CancellationToken.None).ConfigureAwait(false);
    }

    private static string OutcomeOf(DatabaseWorkResult answer) => answer.Code switch
    {
        null => "deleted with its backups",
        AppDatabaseProblems.DatabaseInUse or AppDatabaseProblems.DatabaseNotThere => "not deleted",
        _ => "not known whether deleted"
    };

    // Nobody can ask that server any more, and the entry would stay for ever.
    private async Task TakeOffTheListAsync(ServerVolume volume, Project app, CancellationToken ct)
    {
        if (await apps.FindMachineAsync(volume.SpaceId, volume.MachineId, ct).ConfigureAwait(false) is { } machine)
            throw new AppDatabaseRefusedException($"The server {machine.Name} is still in Squid. Delete the database on it, or delete the server in Squid first.");

        await RemoveAsync(volume, ct).ConfigureAwait(false);
        await TellHistoryAsync(volume, app?.Name ?? volume.AppName, "taken off the list, not deleted", ct).ConfigureAwait(false);
    }

    private async Task RemoveAsync(ServerVolume volume, CancellationToken ct)
    {
        await store.ForgetAsync(volume.Id, ct).ConfigureAwait(false);
        await volumes.RemoveAsync(volume.Id, ct).ConfigureAwait(false);
    }

    private static void EnsureNameIsTyped(string typed, string name)
    {
        if (!string.Equals(typed?.Trim(), name, StringComparison.Ordinal))
            throw new AppDatabaseRefusedException($"Type the name of the app, {name}, to say that its database and the backups may go.");
    }

    // Without asking for the app: it can be deleted.
    private async Task<ServerVolume> FindMadeAsync(int spaceId, int projectId, int databaseId, CancellationToken ct)
    {
        return (await volumes.FindDatabasesAsync(projectId, ct).ConfigureAwait(false)).Find(v => v.Id == databaseId && v.SpaceId == spaceId && v.IsMade) ?? throw new DeploymentEntityNotFoundException("Database", databaseId);
    }
}
