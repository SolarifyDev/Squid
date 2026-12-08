using Squid.Core.Services.Authorization;
using Squid.Core.Services.DeploymentExecution.Exceptions;
using Squid.Core.Services.DeploymentExecution.Transport;
using Squid.Core.Services.Deployments.Environments;
using Squid.Core.Services.Identity;
using Squid.Message.Enums;
using Squid.Message.Enums.Deployments;
using Squid.Message.Models.Authorization;
using Squid.Message.Models.Deployments.Environment;

namespace Squid.Core.Services.Machines;

public interface IEnvironmentTargetKindReader : IScopedDependency
{
    /// <summary>
    /// The kinds of the enabled targets of an environment of the space, found as a deployment finds its targets (any role). The caller must be allowed to view
    /// the environment and its targets there; an environment the caller may not see is answered exactly as one that does not exist, as not found.
    /// </summary>
    Task<EnvironmentTargetKindsDto> GetAsync(int spaceId, int environmentId, CancellationToken ct);
}

public sealed class EnvironmentTargetKindReader(IEnvironmentDataProvider environments, IMachineDataProvider machines, IAuthorizationService authorization, ICurrentUser currentUser) : IEnvironmentTargetKindReader
{
    /// <summary>What reading an environment's target kinds shows: the environment, and the kinds of the machines in it.</summary>
    public static readonly IReadOnlyList<Permission> RequiredPermissions = [Permission.EnvironmentView, Permission.MachineView];

    public async Task<EnvironmentTargetKindsDto> GetAsync(int spaceId, int environmentId, CancellationToken ct)
    {
        var environment = await environments.GetEnvironmentByIdInSpaceAsync(environmentId, spaceId, ct).ConfigureAwait(false);

        if (environment == null || !await MayViewAsync(spaceId, environmentId, ct).ConfigureAwait(false))
            throw new DeploymentEntityNotFoundException("Environment", environmentId);

        var targets = await machines.GetMachinesByFilterAsync([environment.Id], [], ct).ConfigureAwait(false);
        var kinds = targets.Where(m => m.SpaceId == spaceId).Select(m => TargetKinds.Of(m.Endpoint)).OfType<ActionTargetKind>().Distinct().Order().ToList();

        return new EnvironmentTargetKindsDto { EnvironmentId = environment.Id, EnvironmentName = environment.Name, TargetKinds = kinds };
    }

    // An internal caller sees everything; anyone else needs every required permission in the space, covering the environment.
    private async Task<bool> MayViewAsync(int spaceId, int environmentId, CancellationToken ct)
    {
        if (currentUser.IsInternal) return true;

        if (currentUser.Id is not { } userId) return false;

        foreach (var permission in RequiredPermissions)
        {
            var request = new PermissionCheckRequest { UserId = userId, Permission = permission, SpaceId = spaceId, Targets = [new ResourceScopeTarget(EnvironmentId: environmentId)] };

            if (!(await authorization.CheckPermissionAsync(request, ct).ConfigureAwait(false)).IsAuthorized) return false;
        }

        return true;
    }
}
