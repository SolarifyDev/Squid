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

        reader.Setup(r => r.GetInUseAsync(It.IsAny<IReadOnlyCollection<int>>(), It.IsAny<CancellationToken>())).ReturnsAsync(new ProjectAccessInUse(SpacesWith(ProjectAccess.Private), SpacesWith(ProjectAccess.Open), spacesOfTheCallersTeams));
        reader.Setup(r => r.GetLevelsAsync(It.IsAny<IReadOnlyList<PermissionGrants>>(), It.IsAny<IReadOnlyCollection<ResourceScopeTarget>>(), It.IsAny<CancellationToken>())).ReturnsAsync(new ProjectAccessLevels(projects.ToDictionary(p => p.ProjectId, p => p.Access)));

        return reader.Object;

        HashSet<int> SpacesWith(ProjectAccess access) => projects.Where(p => p.Access == access).Select(p => p.SpaceId).ToHashSet();
    }
}
