using Squid.Core.Services.Authorization;
using Squid.Core.Services.OctopusImport.Octopus;
using Squid.Message.Enums;
using Squid.Message.Enums.OctopusImport;
using Squid.Message.Models.OctopusImport;

namespace Squid.Core.Services.OctopusImport;

public sealed partial class OctopusImportConfirmationRunner
{
    // Every resource the plan writes (creates, updates from an earlier import, or fills a missing secret into) needs the owner's matching permission in the destination space.
    private async Task EnsureImportPermissionsAsync(CancellationToken ct)
    {
        foreach (var permission in RequiredPermissions())
        {
            var request = new PermissionCheckRequest { UserId = _ctx.OwnerUserId, Permission = permission, SpaceId = _ctx.SpaceId };

            await authorizationService.EnsurePermissionAsync(request, ct).ConfigureAwait(false);
        }
    }

    // Asked again when a background import starts: a project may have become private since it was confirmed.
    private Task EnsureEveryProjectReachedAsync(CancellationToken ct) => authorizationService.EnsurePermissionAsync(new PermissionCheckRequest { UserId = _ctx.OwnerUserId, Permission = Permission.ProjectCreate, SpaceId = _ctx.SpaceId, ActsOnEveryProject = true }, ct);

    private IEnumerable<Permission> RequiredPermissions()
    {
        var currentResources = _ctx.Snapshot.Graph.Resources.GroupBy(r => r.SourceId, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var previews = _ctx.ValidatedPlan.PreviewPlan.Resources;

        return previews
            .Where(r => OctopusImportPreviewActions.WritesDestination(r.PreviewAction))
            .Select(r => ResolvePermission(r, currentResources, previews))
            .Where(permission => permission.HasValue)
            .Select(permission => permission.Value)
            .Distinct();
    }

    private static Permission? ResolvePermission(OctopusImportResourceResultDto previewResource, IReadOnlyDictionary<string, OctopusResourceNode> currentResources, IReadOnlyList<OctopusImportResourceResultDto> previews)
    {
        if (!currentResources.TryGetValue(previewResource.SourceId, out var resource)) return null;

        return previewResource.PreviewAction switch
        {
            OctopusImportPreviewAction.Update => ResolveUpdatePermission(resource.Kind),
            OctopusImportPreviewAction.FillMissingSecret => ResolveFillPermission(resource.Kind),
            _ => ResolveCreatePermission(resource, previews)
        };
    }

    // A fill writes one secret into an imported variable set or feed: the same edit a user setting it in Squid needs.
    private static Permission? ResolveFillPermission(OctopusResourceKind kind) => kind switch
    {
        OctopusResourceKind.Variable => Permission.VariableEdit,
        OctopusResourceKind.Feed => Permission.FeedEdit,
        _ => null
    };

    private static Permission? ResolveCreatePermission(OctopusResourceNode resource, IReadOnlyList<OctopusImportResourceResultDto> previews)
    {
        return resource.Kind switch
        {
            OctopusResourceKind.ProjectGroup or OctopusResourceKind.Project => Permission.ProjectCreate,
            OctopusResourceKind.Environment => Permission.EnvironmentCreate,
            OctopusResourceKind.Lifecycle => Permission.LifecycleCreate,
            OctopusResourceKind.Feed => Permission.FeedEdit,
            OctopusResourceKind.Account => Permission.AccountCreate,
            OctopusResourceKind.Team => Permission.TeamCreate,
            OctopusResourceKind.LibraryVariableSet => Permission.VariableEdit,
            OctopusResourceKind.Channel => ResolveChannelPermission(resource, previews),
            OctopusResourceKind.VariableSet => Permission.VariableEdit,
            OctopusResourceKind.DeploymentProcess => Permission.ProcessEdit,
            OctopusResourceKind.Release => Permission.ReleaseCreate,
            OctopusResourceKind.Deployment or OctopusResourceKind.ServerTask => Permission.DeploymentCreate,
            _ => null
        };
    }

    // Update rewrites what an earlier import wrote: a release's notes, or a deployment + server-task history unit.
    private static Permission? ResolveUpdatePermission(OctopusResourceKind kind) => kind switch
    {
        OctopusResourceKind.Release => Permission.ReleaseEdit,
        OctopusResourceKind.Deployment or OctopusResourceKind.ServerTask => Permission.DeploymentCreate,
        _ => null
    };

    // A default channel takes over the default channel created with its project (an edit); under a project imported
    // before, confirmation creates it as a regular channel.
    private static Permission ResolveChannelPermission(OctopusResourceNode resource, IReadOnlyList<OctopusImportResourceResultDto> previews)
    {
        var channel = resource.GetSource<OctopusChannelDto>();

        return channel?.IsDefault == true && !IsProjectAlreadyImported(channel.ProjectId, previews) ? Permission.ChannelEdit : Permission.ChannelCreate;
    }

    private static bool IsProjectAlreadyImported(string projectSourceId, IReadOnlyList<OctopusImportResourceResultDto> previews)
        => previews.Any(p => p.SourceType == nameof(OctopusResourceKind.Project) && string.Equals(p.SourceId, projectSourceId, StringComparison.OrdinalIgnoreCase) && p.PreviewAction == OctopusImportPreviewAction.AlreadyImported);
}
