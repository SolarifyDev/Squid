using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Message.Enums;

namespace Squid.Core.Services.Authorization;

/// <summary>Writes the access setting of a project. A deleted project keeps the setting it had, so its remains stay as visible as they were.</summary>
public interface IProjectAccessWriter : IScopedDependency
{
    /// <summary>What the setting was before; null, writing nothing, when there is no such project (any more). Needs a transaction, which keeps the project locked until it ends.</summary>
    Task<ProjectAccess?> SetAsync(int projectId, ProjectAccess access, CancellationToken ct);
}

public sealed class ProjectAccessWriter(IRepository repository) : IProjectAccessWriter
{
    private sealed record LockedProject(int SpaceId);

    // Separate statements on purpose: those after the lock see what whoever held it before has written.
    public async Task<ProjectAccess?> SetAsync(int projectId, ProjectAccess access, CancellationToken ct)
    {
        if (repository.Database.CurrentTransaction == null)
            throw new InvalidOperationException("The access of a project must be set inside a transaction; outside one the project would be unlocked before the setting is written.");

        var project = await LockAsync(projectId, ct).ConfigureAwait(false);

        if (project == null) return null;

        var before = await repository.QueryNoTracking<ProjectAccessSetting>(a => a.ProjectId == projectId).Select(a => a.Access).FirstOrDefaultAsync(ct).ConfigureAwait(false);

        await WriteAsync(projectId, project.SpaceId, access, ct).ConfigureAwait(false);

        return before;
    }

    // Deleting the project takes the same row, so one waits for the other. The space is the stored project's: every check of access goes by it.
    private async Task<LockedProject> LockAsync(int projectId, CancellationToken ct)
    {
        var found = await repository.Database.SqlQuery<LockedProject>($"SELECT space_id FROM project WHERE id = {projectId} FOR NO KEY UPDATE").ToListAsync(ct).ConfigureAwait(false);

        return found.SingleOrDefault();
    }

    private async Task WriteAsync(int projectId, int spaceId, ProjectAccess access, CancellationToken ct)
    {
        if (access == ProjectAccess.FollowsSpace)
            await repository.ExecuteDeleteAsync<ProjectAccessSetting>(a => a.ProjectId == projectId, ct).ConfigureAwait(false);
        else
            await repository.Database.ExecuteSqlAsync($"INSERT INTO project_access (project_id, space_id, access) VALUES ({projectId}, {spaceId}, {(int)access}) ON CONFLICT (project_id) DO UPDATE SET space_id = EXCLUDED.space_id, access = EXCLUDED.access", ct).ConfigureAwait(false);
    }
}
