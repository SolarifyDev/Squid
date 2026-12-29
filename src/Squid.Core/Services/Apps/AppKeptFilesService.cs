using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Apps;
using Squid.Core.Services.Authorization.Scopes;
using Squid.Core.Services.DeploymentExecution.Exceptions;
using Squid.Core.Services.Events;
using Squid.Core.Services.Publishing.ServerVolumes;
using Squid.Message.Commands.Apps;
using Squid.Message.Enums.Events;
using Squid.Message.Models.Apps;
using Squid.Message.Models.Events;
using Squid.Message.Requests;
using Squid.Message.Response;
using Machine = Squid.Core.Persistence.Entities.Deployments.Machine;
using ProjectEntity = Squid.Core.Persistence.Entities.Deployments.Project;

namespace Squid.Core.Services.Apps;

public interface IAppKeptFilesService : IScopedDependency
{
    Task<List<AppKeptFilesDto>> GetAsync(int spaceId, int projectId, CancellationToken ct);

    Task<PagedResult<AppKeptFilesDto>> GetOfDeletedAppsAsync(int spaceId, PagedRequest page, CancellationToken ct);

    Task<AppKeptFilesStateDto> LookAsync(int spaceId, int projectId, int keptFilesId, CancellationToken ct);

    Task DeleteAsync(DeleteAppKeptFilesCommand command, CancellationToken ct);

    Task ForgetAsync(ForgetAppKeptFilesCommand command, CancellationToken ct);
}

public sealed class AppKeptFilesService(IAppPlacementDataProvider apps, IServerVolumeStore volumes, IKeptFilesOnServer servers, IResourceScopeFilter scopes, IEventService events, IUnitOfWork unitOfWork) : IAppKeptFilesService
{
    public async Task<List<AppKeptFilesDto>> GetAsync(int spaceId, int projectId, CancellationToken ct)
    {
        var app = await FindAppAsync(spaceId, projectId, ct).ConfigureAwait(false);

        return (await volumes.FindFilesAsync(projectId, ct).ConfigureAwait(false)).ConvertAll(volume => Describe(volume, app));
    }

    public async Task<PagedResult<AppKeptFilesDto>> GetOfDeletedAppsAsync(int spaceId, PagedRequest page, CancellationToken ct)
    {
        if (await scopes.RestrictsAsync<ProjectEntity>(ct).ConfigureAwait(false)) return new PagedResult<AppKeptFilesDto>();

        var left = await volumes.FindFilesOfDeletedAppsAsync(spaceId, ct).ConfigureAwait(false);

        return new PagedResult<AppKeptFilesDto> { Items = left.Skip(page.Skip).Take(page.Take).Select(volume => Describe(volume, null)).ToList(), TotalCount = left.Count };
    }

    public async Task<AppKeptFilesStateDto> LookAsync(int spaceId, int projectId, int keptFilesId, CancellationToken ct)
    {
        var volume = await FindVolumeAsync(spaceId, projectId, keptFilesId, ct).ConfigureAwait(false);
        var machine = await FindMachineAsync(volume, ct).ConfigureAwait(false);
        var answer = await servers.LookAsync(machine, volume, ct).ConfigureAwait(false);

        return new AppKeptFilesStateDto { Exists = answer.State == KeptFilesAnswer.Present, Size = answer.Size.Length == 0 ? null : answer.Size, UsedBy = [.. answer.UsedBy] };
    }

    // The history says it before the server is asked, and how it ended whoever still waits for that: the files of a person are never gone without a word.
    public async Task DeleteAsync(DeleteAppKeptFilesCommand command, CancellationToken ct)
    {
        var volume = await FindVolumeAsync(command.SpaceId.GetValueOrDefault(), command.ProjectId, command.KeptFilesId, ct).ConfigureAwait(false);
        var app = await apps.FindAppAsync(volume.SpaceId, volume.ProjectId, ct).ConfigureAwait(false);
        var name = app?.Name ?? volume.AppName;

        EnsureNameIsTyped(command.AppName, name);

        if (command.ServerIsGone)
        {
            await TakeOffTheListAsync(volume, name, ct).ConfigureAwait(false);
            return;
        }

        var machine = await FindMachineAsync(volume, ct).ConfigureAwait(false);

        await TellHistoryAsync(volume, name, "being deleted", ct).ConfigureAwait(false);

        var answer = await AskToDeleteAsync(machine, volume, name, ct).ConfigureAwait(false);

        EnsureDeleted(answer);

        await volumes.RemoveAsync(volume.Id, CancellationToken.None).ConfigureAwait(false);
    }

    private async Task<KeptFilesAnswer> AskToDeleteAsync(Machine machine, ServerVolume volume, string appName, CancellationToken ct)
    {
        var outcome = "not known whether deleted";

        try
        {
            var answer = await servers.DeleteAsync(machine, volume, ct).ConfigureAwait(false);

            outcome = IsGone(answer) ? "deleted" : "not deleted";

            return answer;
        }
        finally
        {
            await TellHistoryAsync(volume, appName, outcome, CancellationToken.None).ConfigureAwait(false);
        }
    }

    // Nobody can ask that server any more, and the entry would stay for ever.
    private async Task TakeOffTheListAsync(ServerVolume volume, string appName, CancellationToken ct)
    {
        if (await apps.FindMachineAsync(volume.SpaceId, volume.MachineId, ct).ConfigureAwait(false) is { } machine)
            throw new KeptFilesNotDeletableException($"the server {machine.Name} is still in Squid. Delete the files on it, or delete the server in Squid first.");

        await volumes.RemoveAsync(volume.Id, ct).ConfigureAwait(false);
        await TellHistoryAsync(volume, appName, "taken off the list, not deleted", ct).ConfigureAwait(false);
    }

    public async Task ForgetAsync(ForgetAppKeptFilesCommand command, CancellationToken ct)
    {
        var app = await FindAppAsync(command.SpaceId.GetValueOrDefault(), command.ProjectId, ct).ConfigureAwait(false);
        var forgotten = await volumes.ForgetFilesAsync(command.ProjectId, command.KeptFilesId, ct).ConfigureAwait(false) ?? throw new DeploymentEntityNotFoundException("Kept files", command.KeptFilesId);

        await TellHistoryAsync(forgotten, app.Name, "said to be lost", ct).ConfigureAwait(false);
    }

    // Saved at once, so that it is there whatever comes next.
    private async Task TellHistoryAsync(ServerVolume volume, string appName, string became, CancellationToken ct)
    {
        await events.RecordAsync(ChangeOf(volume, appName, became), ct).ConfigureAwait(false);
        await unitOfWork.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    private static void EnsureNameIsTyped(string typed, string name)
    {
        if (!string.Equals(typed?.Trim(), name, StringComparison.Ordinal))
            throw new KeptFilesNotDeletableException($"type the name of the app, {name}, to say that its files may go.");
    }

    // Files that are gone already are as good as deleted, so asking a second time ends well.
    private static bool IsGone(KeptFilesAnswer answer) => answer.State is KeptFilesAnswer.Deleted or KeptFilesAnswer.Missing;

    private static void EnsureDeleted(KeptFilesAnswer answer)
    {
        if (IsGone(answer)) return;

        throw new KeptFilesNotDeletableException(answer.State == KeptFilesAnswer.Used
            ? $"the container {string.Join(", ", answer.UsedBy)} on the server still has them. Publish a version that keeps no folder, or remove that container on the server first."
            : "the volume on the server does not say that it is this app's.");
    }

    private async Task<ProjectEntity> FindAppAsync(int spaceId, int projectId, CancellationToken ct) => await apps.FindAppAsync(spaceId, projectId, ct).ConfigureAwait(false) ?? throw new DeploymentEntityNotFoundException("App", projectId);

    // Without asking for the app: it can be deleted.
    private async Task<ServerVolume> FindVolumeAsync(int spaceId, int projectId, int id, CancellationToken ct)
    {
        return (await volumes.FindFilesAsync(projectId, ct).ConfigureAwait(false)).FirstOrDefault(v => v.Id == id && v.SpaceId == spaceId) ?? throw new DeploymentEntityNotFoundException("Kept files", id);
    }

    private async Task<Machine> FindMachineAsync(ServerVolume volume, CancellationToken ct)
    {
        var machine = await apps.FindMachineAsync(volume.SpaceId, volume.MachineId, ct).ConfigureAwait(false) ?? throw new DeploymentEntityNotFoundException("Machine", volume.MachineId);

        return machine.IsDisabled ? throw new KeptFilesServerException(machine.Name, "it is turned off in Squid") : machine;
    }

    private static AppKeptFilesDto Describe(ServerVolume volume, ProjectEntity app) => new() { Id = volume.Id, ProjectId = volume.ProjectId, AppName = app?.Name ?? volume.AppName, MachineId = volume.MachineId, MachineName = volume.MachineName, EnvironmentId = volume.EnvironmentId, EnvironmentName = volume.EnvironmentName, Folder = volume.Folder, Volume = volume.Volume, CreatedDate = volume.CreatedDate };

    // A change of the app, which every server version and page can show.
    private static RecordEventRequest ChangeOf(ServerVolume volume, string appName, string became) => new()
    {
        Category = EventCategory.DocumentModified,
        SpaceId = volume.SpaceId,
        ProjectId = volume.ProjectId,
        DocumentId = volume.ProjectId,
        References = new DocumentEventReferences
        {
            DocumentType = "Project",
            Name = appName,
            DocumentId = volume.ProjectId,
            Changes = [new DocumentFieldChange { Field = "KeptFiles", OldValue = $"{volume.Folder} in {volume.Volume} on {volume.MachineName}", NewValue = became }]
        }
    };
}
