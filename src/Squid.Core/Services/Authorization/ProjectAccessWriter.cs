using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Message.Enums;

namespace Squid.Core.Services.Authorization;

/// <summary>Writes the access setting of a project. A deleted project keeps the setting it had, so its remains stay as visible as they were.</summary>
public interface IProjectAccessWriter : IScopedDependency
{
    /// <summary>False, writing nothing, when there is no such project (any more). Part of the caller's transaction when there is one.</summary>
    Task<bool> TrySetAsync(int projectId, ProjectAccess access, CancellationToken ct);
}

public sealed class ProjectAccessWriter(IRepository repository) : IProjectAccessWriter
{
    private sealed record LockedProject(int SpaceId);

    public async Task<bool> TrySetAsync(int projectId, ProjectAccess access, CancellationToken ct)
    {
        if (repository.Database.CurrentTransaction != null) return await SetLockedAsync(projectId, access, ct).ConfigureAwait(false);

        await using var transaction = await repository.Database.BeginTransactionAsync(ct).ConfigureAwait(false);

        var isSet = await SetLockedAsync(projectId, access, ct).ConfigureAwait(false);

        await transaction.CommitAsync(ct).ConfigureAwait(false);

        return isSet;
    }

    // Two statements on purpose: the second sees what whoever held the lock before has written.
    private async Task<bool> SetLockedAsync(int projectId, ProjectAccess access, CancellationToken ct)
    {
        var project = await LockAsync(projectId, ct).ConfigureAwait(false);

        if (project == null) return false;

        if (access == ProjectAccess.FollowsSpace)
            await repository.ExecuteDeleteAsync<ProjectAccessSetting>(a => a.ProjectId == projectId, ct).ConfigureAwait(false);
        else
            await repository.Database.ExecuteSqlAsync($"INSERT INTO project_access (project_id, space_id, access) VALUES ({projectId}, {project.SpaceId}, {(int)access}) ON CONFLICT (project_id) DO UPDATE SET space_id = EXCLUDED.space_id, access = EXCLUDED.access", ct).ConfigureAwait(false);

        return true;
    }

    // Deleting the project takes the same row, so one waits for the other. The space is the stored project's: every check of access goes by it.
    private async Task<LockedProject> LockAsync(int projectId, CancellationToken ct)
    {
        var found = await repository.Database.SqlQuery<LockedProject>($"SELECT space_id FROM project WHERE id = {projectId} FOR NO KEY UPDATE").ToListAsync(ct).ConfigureAwait(false);

        return found.SingleOrDefault();
    }
}
