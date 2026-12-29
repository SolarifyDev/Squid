using Squid.Core.Persistence.Entities.Apps;
using Squid.Core.Services.DeploymentExecution.Exceptions;
using Squid.Core.Services.Publishing.ServerVolumes;
using Squid.Message.Commands.Apps;
using Squid.Message.Models.Apps;

namespace Squid.Core.Services.Apps;

public interface IAppKeptFilesService : IScopedDependency
{
    Task<List<AppKeptFilesDto>> GetAsync(int spaceId, int projectId, CancellationToken ct);

    Task ForgetAsync(ForgetAppKeptFilesCommand command, CancellationToken ct);
}

public sealed class AppKeptFilesService(IAppPlacementDataProvider apps, IServerVolumeStore volumes) : IAppKeptFilesService
{
    public async Task<List<AppKeptFilesDto>> GetAsync(int spaceId, int projectId, CancellationToken ct)
    {
        await EnsureAppAsync(spaceId, projectId, ct).ConfigureAwait(false);

        return (await volumes.FindFilesAsync(projectId, ct).ConfigureAwait(false)).ConvertAll(Describe);
    }

    public async Task ForgetAsync(ForgetAppKeptFilesCommand command, CancellationToken ct)
    {
        await EnsureAppAsync(command.SpaceId.GetValueOrDefault(), command.ProjectId, ct).ConfigureAwait(false);

        if (!await volumes.ForgetFilesAsync(command.ProjectId, command.KeptFilesId, ct).ConfigureAwait(false))
            throw new DeploymentEntityNotFoundException("Kept files", command.KeptFilesId);
    }

    private async Task EnsureAppAsync(int spaceId, int projectId, CancellationToken ct)
    {
        if (await apps.FindAppAsync(spaceId, projectId, ct).ConfigureAwait(false) == null)
            throw new DeploymentEntityNotFoundException("App", projectId);
    }

    private static AppKeptFilesDto Describe(ServerVolume volume) => new() { Id = volume.Id, MachineId = volume.MachineId, EnvironmentId = volume.EnvironmentId, Folder = volume.Folder, Volume = volume.Volume, CreatedDate = volume.CreatedDate };
}
