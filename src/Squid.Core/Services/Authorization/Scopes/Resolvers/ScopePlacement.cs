using Squid.Message.Models.Authorization;

namespace Squid.Core.Services.Authorization.Scopes.Resolvers;

/// <summary>Builds targets from stored ids, where zero means "not bound" (a server task that is not a deployment has project 0).</summary>
internal static class ScopePlacement
{
    public static ResourceScopeTarget Of(int projectId, int projectGroupId, int environmentId = 0) => new(Bound(projectId), Bound(projectGroupId), Bound(environmentId));

    public static ResourceScopeTarget OfGroup(int projectGroupId) => new(ProjectGroupId: Bound(projectGroupId));

    public static ResourceScopeTarget OfEnvironment(int environmentId) => new(EnvironmentId: Bound(environmentId));

    private static int? Bound(int id) => id > 0 ? id : null;
}
