using Squid.Core.Services.Authorization;
using Squid.Core.Services.Authorization.Scopes;
using Squid.Core.Services.DeploymentExecution.Exceptions;
using Squid.Core.Services.Deployments.Snapshots;
using Squid.Core.Services.Identity;
using Squid.Core.Services.Publishing.AppVariables;
using Squid.Message.Enums;
using Squid.Message.Models.Apps;
using Squid.Message.Models.Authorization;
using ProjectEntity = Squid.Core.Persistence.Entities.Deployments.Project;

namespace Squid.Core.Services.Apps;

public interface IAppVariablesQueryService : IScopedDependency
{
    /// <summary>The variables of the app in the environment its next publish goes to. Refused when the caller may not see variables there; empty while the app has no deployment.</summary>
    Task<AppVariablesDto> GetAsync(int spaceId, int projectId, CancellationToken ct);
}

public sealed class AppVariablesQueryService(IAppPlacementDataProvider apps, IAppVariableDataProvider variables, IDeploymentSnapshotService snapshots, IResourceScopeGuard scopeGuard, IAuthorizationService authorization, ICurrentUser currentUser) : IAppVariablesQueryService
{
    public async Task<AppVariablesDto> GetAsync(int spaceId, int projectId, CancellationToken ct)
    {
        var app = await apps.FindAppAsync(spaceId, projectId, ct).ConfigureAwait(false) ?? throw new DeploymentEntityNotFoundException("App", projectId);
        var last = await apps.FindLastDeploymentAsync(app.Id, ct).ConfigureAwait(false);

        if (last == null) return new AppVariablesDto();

        var scope = new ResourceScopeTarget(app.Id, app.ProjectGroupId, last.EnvironmentId);

        // The message names the project only; a role may let somebody see variables in other environments than this one.
        await scopeGuard.EnsureAsync(app.SpaceId, [scope], ct).ConfigureAwait(false);

        var stored = await variables.GetAsync(app.VariableSetId, ct).ConfigureAwait(false);
        var online = await LoadOnlineAsync(app, last.EnvironmentId, ct).ConfigureAwait(false);

        return new AppVariablesDto { CanEdit = await MayEditAsync(app.SpaceId, scope, ct).ConfigureAwait(false), Items = AppVariableProjection.Describe(stored, online, last.EnvironmentId) };
    }

    private async Task<List<StoredAppVariable>> LoadOnlineAsync(ProjectEntity app, int environmentId, CancellationToken ct)
    {
        var (isOnline, snapshotId) = await apps.FindOnlineVariablesAsync(app.Id, environmentId, ct).ConfigureAwait(false);

        if (!isOnline) return [];
        if (snapshotId == null) return null;

        var snapshot = await snapshots.LoadVariableSetSnapshotAsync(snapshotId.Value, ct).ConfigureAwait(false);

        return AppVariableProjection.Read(snapshot.Data.Variables, app.VariableSetId);
    }

    // As publishing asks for it.
    private async Task<bool> MayEditAsync(int spaceId, ResourceScopeTarget scope, CancellationToken ct)
    {
        if (currentUser.IsInternal) return true;
        if (currentUser.Id is not { } userId) return false;

        return (await authorization.CheckPermissionAsync(new PermissionCheckRequest { UserId = userId, Permission = Permission.VariableEdit, SpaceId = spaceId, Targets = [scope] }, ct).ConfigureAwait(false)).IsAuthorized;
    }
}
