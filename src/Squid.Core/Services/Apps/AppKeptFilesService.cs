using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Apps;
using Squid.Core.Services.DeploymentExecution.Exceptions;
using Squid.Core.Services.Events;
using Squid.Core.Services.Publishing.ServerVolumes;
using Squid.Message.Commands.Apps;
using Squid.Message.Enums.Events;
using Squid.Message.Models.Apps;
using Squid.Message.Models.Events;
using ProjectEntity = Squid.Core.Persistence.Entities.Deployments.Project;

namespace Squid.Core.Services.Apps;

public interface IAppKeptFilesService : IScopedDependency
{
    Task<List<AppKeptFilesDto>> GetAsync(int spaceId, int projectId, CancellationToken ct);

    Task ForgetAsync(ForgetAppKeptFilesCommand command, CancellationToken ct);
}

public sealed class AppKeptFilesService(IAppPlacementDataProvider apps, IServerVolumeStore volumes, IEventService events, IUnitOfWork unitOfWork) : IAppKeptFilesService
{
    public async Task<List<AppKeptFilesDto>> GetAsync(int spaceId, int projectId, CancellationToken ct)
    {
        await FindAppAsync(spaceId, projectId, ct).ConfigureAwait(false);

        return (await volumes.FindFilesAsync(projectId, ct).ConfigureAwait(false)).ConvertAll(Describe);
    }

    public async Task ForgetAsync(ForgetAppKeptFilesCommand command, CancellationToken ct)
    {
        var app = await FindAppAsync(command.SpaceId.GetValueOrDefault(), command.ProjectId, ct).ConfigureAwait(false);
        var forgotten = await volumes.ForgetFilesAsync(command.ProjectId, command.KeptFilesId, ct).ConfigureAwait(false) ?? throw new DeploymentEntityNotFoundException("Kept files", command.KeptFilesId);

        await events.RecordAsync(ForgottenEvent(forgotten, app.Name), ct).ConfigureAwait(false);
        await unitOfWork.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    private async Task<ProjectEntity> FindAppAsync(int spaceId, int projectId, CancellationToken ct) => await apps.FindAppAsync(spaceId, projectId, ct).ConfigureAwait(false) ?? throw new DeploymentEntityNotFoundException("App", projectId);

    private static AppKeptFilesDto Describe(ServerVolume volume) => new() { Id = volume.Id, MachineId = volume.MachineId, MachineName = volume.MachineName, EnvironmentId = volume.EnvironmentId, Folder = volume.Folder, Volume = volume.Volume, CreatedDate = volume.CreatedDate };

    // A change of the app, which every server version and page can show.
    private static RecordEventRequest ForgottenEvent(ServerVolume volume, string appName) => new()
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
            Changes = [new DocumentFieldChange { Field = "KeptFiles", OldValue = $"{volume.Folder} in {volume.Volume} on {volume.MachineName}", NewValue = "said to be lost" }]
        }
    };
}
