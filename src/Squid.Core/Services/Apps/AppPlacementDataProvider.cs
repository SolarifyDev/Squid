using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Deployments.ServerTask;
using Squid.Core.Services.Publishing;
using Squid.Message.Constants;
using ProjectEntity = Squid.Core.Persistence.Entities.Deployments.Project;
using ServerTaskEntity = Squid.Core.Persistence.Entities.Deployments.ServerTask;

namespace Squid.Core.Services.Apps;

/// <summary>What publishing an app has to look up to place it.</summary>
public interface IAppPlacementDataProvider : IScopedDependency
{
    /// <summary>The project, when it is in the space and was made by publishing; null otherwise.</summary>
    Task<ProjectEntity> FindAppAsync(int spaceId, int projectId, CancellationToken ct);

    Task<Machine> FindMachineAsync(int spaceId, int machineId, CancellationToken ct);

    /// <summary>The app's newest deployment, whatever came of it; null when it never had one.</summary>
    Task<Deployment> FindLastDeploymentAsync(int projectId, CancellationToken ct);

    /// <summary>The variables, as they were taken for it, of the newest deployment there that succeeded: the version that is online. The snapshot is null when nothing is online, or when it is not known.</summary>
    Task<(bool IsOnline, int? VariableSnapshotId)> FindOnlineVariablesAsync(int projectId, int environmentId, CancellationToken ct);

    /// <summary>The target roles of the process steps publishing made.</summary>
    Task<List<string>> GetRolesAsync(int processId, CancellationToken ct);
}

public sealed class AppPlacementDataProvider(IRepository repository) : IAppPlacementDataProvider
{
    public async Task<ProjectEntity> FindAppAsync(int spaceId, int projectId, CancellationToken ct)
    {
        var project = await repository.QueryNoTracking<ProjectEntity>(p => p.Id == projectId && p.SpaceId == spaceId).FirstOrDefaultAsync(ct).ConfigureAwait(false);

        return PublishedProjectMarker.TryParse(project?.Json) == null ? null : project;
    }

    public async Task<Machine> FindMachineAsync(int spaceId, int machineId, CancellationToken ct)
    {
        return await repository.QueryNoTracking<Machine>(m => m.Id == machineId && m.SpaceId == spaceId).FirstOrDefaultAsync(ct).ConfigureAwait(false);
    }

    public async Task<Deployment> FindLastDeploymentAsync(int projectId, CancellationToken ct)
    {
        return await repository.QueryNoTracking<Deployment>(d => d.ProjectId == projectId).OrderByDescending(d => d.Id).FirstOrDefaultAsync(ct).ConfigureAwait(false);
    }

    public async Task<(bool IsOnline, int? VariableSnapshotId)> FindOnlineVariablesAsync(int projectId, int environmentId, CancellationToken ct)
    {
        var succeeded = from d in repository.QueryNoTracking<Deployment>(d => d.ProjectId == projectId && d.EnvironmentId == environmentId)
                        join t in repository.QueryNoTracking<ServerTaskEntity>(t => t.State == TaskState.Success) on d.TaskId equals t.Id
                        orderby d.Id descending
                        select new { d.VariableSetSnapshotId };

        var online = await succeeded.FirstOrDefaultAsync(ct).ConfigureAwait(false);

        return (online != null, online?.VariableSetSnapshotId);
    }

    public async Task<List<string>> GetRolesAsync(int processId, CancellationToken ct)
    {
        var owned = from step in repository.QueryNoTracking<DeploymentStep>(s => s.ProcessId == processId)
                    join mark in repository.QueryNoTracking<DeploymentStepProperty>(p => p.PropertyName == PublishedProjectMarker.OwnedStepProperty) on step.Id equals mark.StepId
                    join roles in repository.QueryNoTracking<DeploymentStepProperty>(p => p.PropertyName == SpecialVariables.Step.TargetRoles) on step.Id equals roles.StepId
                    select roles.PropertyValue;

        var values = await owned.ToListAsync(ct).ConfigureAwait(false);

        return values.SelectMany(v => (v ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }
}
