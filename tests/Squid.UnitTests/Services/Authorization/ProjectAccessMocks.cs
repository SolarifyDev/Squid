using System.Linq;
using Squid.Core.Services.Authorization;
using Squid.Message.Enums;
using Squid.Message.Models.Authorization;

namespace Squid.UnitTests.Services.Authorization;

/// <summary>Project access settings for tests of authorization. With no project given, it is an installation where every project follows space access.</summary>
public static class ProjectAccessMocks
{
    public static IProjectAccessReader Reader(params (int ProjectId, int SpaceId, ProjectAccess Access)[] projects) => Reader([], projects);

    public static IProjectAccessReader Reader(HashSet<int> spacesOfTheCallersTeams, params (int ProjectId, int SpaceId, ProjectAccess Access)[] projects)
    {
        var reader = new Mock<IProjectAccessReader>();

        reader.Setup(r => r.GetInUseAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new ProjectAccessInUse(projects.Any(p => p.Access == ProjectAccess.Private), projects.Where(p => p.Access == ProjectAccess.Open).Select(p => p.SpaceId).ToHashSet()));
        reader.Setup(r => r.GetLevelsAsync(It.IsAny<IReadOnlyList<PermissionGrants>>(), It.IsAny<IReadOnlyCollection<ResourceScopeTarget>>(), It.IsAny<CancellationToken>())).ReturnsAsync(new ProjectAccessLevels(projects.ToDictionary(p => p.ProjectId, p => p.Access)));
        reader.Setup(r => r.GetTeamSpaceIdsAsync(It.IsAny<IReadOnlyCollection<int>>(), It.IsAny<CancellationToken>())).ReturnsAsync(spacesOfTheCallersTeams);

        return reader.Object;
    }
}
