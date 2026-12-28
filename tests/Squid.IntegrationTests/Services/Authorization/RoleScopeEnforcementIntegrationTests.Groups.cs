using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Message.Commands.Deployments.ProjectGroup;
using Squid.Message.Enums;
using Squid.Message.Requests.Deployments.ProjectGroup;

namespace Squid.IntegrationTests.Services.Authorization;

/// <summary>A member who sees a project because it is open sees its group in the list, and is answered the same when asking for that one group.</summary>
public partial class RoleScopeEnforcementIntegrationTests
{
    // Project 2 is in group B, project 1 in group A.
    [Theory]
    [InlineData(ProjectAccess.Open, Holds.MembershipOnly, Refused, Allowed)]
    [InlineData(ProjectAccess.Open, Holds.CreateOnly, Refused, Allowed)]
    [InlineData(ProjectAccess.Open, Holds.WholeSpace, Allowed, Allowed)]
    [InlineData(ProjectAccess.Open, Holds.ProjectOneInPerson, Refused, Refused)]
    [InlineData(ProjectAccess.FollowsSpace, Holds.MembershipOnly, Refused, Refused)]
    [InlineData(ProjectAccess.Private, Holds.MembershipOnly, Refused, Refused)]
    public async Task GroupOfAnOpenProject_IsReadByEveryMember(ProjectAccess access, Holds holds, string groupA, string groupB)
    {
        var w = await SeedAsync();
        await SetAccessAsync(w.Project2, access);
        await GiveAsync(holds, w);

        (await ReadGroupAsync(w.GroupA)).ShouldBe(groupA);
        (await ReadGroupAsync(w.GroupB)).ShouldBe(groupB);
    }

    [Fact]
    public async Task GroupOfAnOpenProject_SaysNothingOfTheGroupOfAPrivateOne()
    {
        var w = await SeedAsync();
        await SetAccessAsync(w.Project1, ProjectAccess.Open);
        await SetAccessAsync(w.Project2, ProjectAccess.Private);
        await GiveAsync(Holds.MembershipOnly, w);

        (await ReadGroupAsync(w.GroupA)).ShouldBe(Allowed);
        (await ReadGroupAsync(w.GroupB)).ShouldBe(Refused);
    }

    [Fact]
    public async Task GroupOfAnOpenProject_IsNotReadOnceTheProjectIsDeleted_AndIsNeverChanged()
    {
        var w = await SeedAsync();
        await SetAccessAsync(w.Project2, ProjectAccess.Open);
        await GiveAsync(Holds.MembershipOnly, w);

        (await AnswerAsync(m => m.SendAsync<DeleteProjectGroupsCommand, DeleteProjectGroupsResponse>(new DeleteProjectGroupsCommand { SpaceId = 1, Ids = [w.GroupB] }))).ShouldBe(Refused);

        await Run<SquidDbContext>(async db => { db.Set<Project>().Remove(await db.Set<Project>().FindAsync(w.Project2)); await db.SaveChangesAsync(); });

        (await ReadGroupAsync(w.GroupB)).ShouldBe(Refused);
    }

    private Task<string> ReadGroupAsync(int id) => AnswerAsync(m => m.RequestAsync<GetProjectGroupRequest, GetProjectGroupResponse>(new GetProjectGroupRequest { SpaceId = 1, Id = id }));
}
