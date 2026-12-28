using Squid.Message.Enums;
using Squid.Message.Requests.OctopusImport;

namespace Squid.IntegrationTests.Services.Authorization;

/// <summary>An Octopus import reads every project of the space and writes over them, so it is refused to whoever one of them is hidden from, and to nobody else.</summary>
public partial class RoleScopeEnforcementIntegrationTests
{
    [Theory]
    [InlineData(ProjectAccess.Private, Holds.SpaceOwner, Allowed)]
    [InlineData(ProjectAccess.Private, Holds.WholeSpace, Refused)]
    [InlineData(ProjectAccess.Private, Holds.GroupB, Refused)]
    [InlineData(ProjectAccess.Private, Holds.ProjectTwoInPerson, Refused)]
    [InlineData(ProjectAccess.Open, Holds.WholeSpace, Allowed)]
    [InlineData(ProjectAccess.FollowsSpace, Holds.WholeSpace, Allowed)]
    [InlineData(ProjectAccess.FollowsSpace, Holds.GroupB, Allowed)]
    public async Task OctopusImport_NeedsARoleThatReachesEveryProject(ProjectAccess access, Holds holds, string expected)
    {
        var w = await SeedAsync();
        await SetAccessAsync(w.Project2, access);
        await GiveAsync(holds, w);

        (await AnswerAsync(m => m.RequestAsync<ListOctopusImportSessionsRequest, ListOctopusImportSessionsResponse>(new ListOctopusImportSessionsRequest { SpaceId = 1 }))).ShouldBe(expected);
    }
}
