using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Services.Authorization.Exceptions;
using Squid.Message.Commands.Authorization;
using Squid.Message.Enums;
using Squid.Message.Models.Authorization;

namespace Squid.Core.Services.Authorization;

// Every write of an assignment keeps it inside the space it may grant in (see RoleAssignmentSpaceRule); a system administrator may still write anything.
public partial class UserRoleService
{
    private async Task EnsureAssignmentInTeamSpaceAsync(int teamId, int? spaceId, CancellationToken ct)
    {
        var team = (await resourceScopeResolvers.Get(ResourceKind.Team).LocateAsync([teamId], ct).ConfigureAwait(false)).SingleOrDefault();

        if (team == null || RoleAssignmentSpaceRule.Allows(EffectiveSpaceOf(team), spaceId)) return;

        await RefuseUnlessSystemAdministratorAsync(RoleAssignmentSpaceRule.Refusal(teamId, EffectiveSpaceOf(team), spaceId), ct).ConfigureAwait(false);
    }

    // The space the team resolver places the team in (a space's owners team in the space it owns), 0 for a system team.
    private static int EffectiveSpaceOf(LocatedResource team) => team.SpaceId ?? 0;

    // A scope of an assignment at system level narrows it in every space, so only a scope of an assignment in a space is held to that space.
    private async Task EnsureScopeInAssignmentSpaceAsync(ScopedUserRole assignment, UpdateRoleScopeCommand command, CancellationToken ct)
    {
        if (assignment.SpaceId is not { } spaceId) return;

        await EnsureInSpaceAsync(ResourceKind.Project, command.ProjectIds, spaceId, ct).ConfigureAwait(false);
        await EnsureInSpaceAsync(ResourceKind.Environment, command.EnvironmentIds, spaceId, ct).ConfigureAwait(false);
        await EnsureInSpaceAsync(ResourceKind.ProjectGroup, command.ProjectGroupIds, spaceId, ct).ConfigureAwait(false);
    }

    // Ids that match nothing are kept as before: they narrow the role to nothing and refer to no other space.
    private async Task EnsureInSpaceAsync(ResourceKind kind, List<int> ids, int spaceId, CancellationToken ct)
    {
        if (ids == null || ids.Count == 0) return;

        var located = await resourceScopeResolvers.Get(kind).LocateAsync(ids, ct).ConfigureAwait(false);
        var foreign = RoleAssignmentSpaceRule.ForeignIds(located, spaceId);

        if (foreign.Count == 0) return;

        await RefuseUnlessSystemAdministratorAsync(new RoleScopeInAnotherSpaceException(kind, foreign, spaceId), ct).ConfigureAwait(false);
    }

    private async Task RefuseUnlessSystemAdministratorAsync(InvalidOperationException refusal, CancellationToken ct)
    {
        if (await CallerHoldsAdministerSystemAsync(ct).ConfigureAwait(false)) return;

        throw refusal;
    }
}
