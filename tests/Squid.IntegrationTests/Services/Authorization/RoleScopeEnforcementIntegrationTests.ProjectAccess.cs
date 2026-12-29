using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Services.Authorization;
using Squid.Core.Services.Authorization.Exceptions;
using Squid.Core.Services.DataSeeding;
using Squid.Core.Services.Deployments.Project;
using Squid.Core.Services.Identity;
using Squid.Core.Services.Teams;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Deployments.Interruptions;
using Squid.Message.Commands.Deployments.Project;
using Squid.Message.Enums;
using Squid.Message.Enums.Deployments;
using Squid.Message.Models.Deployments.Project;
using Squid.Message.Requests.Deployments.Deployment;
using Squid.Message.Requests.Deployments.Project;
using Squid.Message.Requests.Deployments.Release;
using Squid.Message.Requests.Deployments.ServerTask;
using Squid.Message.Requests.Events;

namespace Squid.IntegrationTests.Services.Authorization;

/// <summary>
/// Private and open projects and roles given to one person, over the same requests and lists. Project 2 changes its access setting; project 1
/// follows the space. Real mediator pipeline, real Postgres.
/// </summary>
public partial class RoleScopeEnforcementIntegrationTests
{
    /// <summary>What the caller holds. The Viewer in a team holds nothing on projects, only the membership.</summary>
    public enum Holds { WholeSpace, SpaceOwner, GroupB, ProductionOnly, StagingOnly, ProjectTwoInPerson, ProjectOneInPerson, NoProjectLeftInPerson, WholeSpaceInPerson, MembershipOnly, CreateOnly }

    private const string Allowed = "allowed";
    private const string Refused = "refused";
    private const string Missing = "missing";
    private const int Nothing = 987654;

    // Whoever does not reach the project is told what they are told about one that does not exist, whether their role would cover it otherwise or not.
    [Theory]
    [InlineData(Holds.WholeSpace, Missing)]
    [InlineData(Holds.WholeSpaceInPerson, Missing)]
    [InlineData(Holds.GroupB, Missing)]
    [InlineData(Holds.SpaceOwner, Allowed)]
    [InlineData(Holds.ProjectTwoInPerson, Allowed)]
    [InlineData(Holds.ProjectOneInPerson, Missing)]
    [InlineData(Holds.NoProjectLeftInPerson, Missing)]
    public async Task PrivateProject_AnswersEveryRequestAboutIt_TheSameWay(Holds holds, string expected)
    {
        var w = await SeedAsync();
        await SetAccessAsync(w.Project2, ProjectAccess.Private);
        await GiveAsync(holds, w);

        var answers = await AnswersAboutProjectTwoAsync(w);

        // Most say it does not exist; one that names no space is refused, whatever it names.
        if (expected == Missing) answers.ShouldNotContain(answer => answer.EndsWith(Allowed, StringComparison.Ordinal));

        answers.ShouldBe(expected == Missing ? await AnswersAboutProjectTwoAsync(WithoutProjectTwo(w)) : CasesOnProjectTwo.Select(c => $"{c.Key}: {expected}").ToList());
    }

    private async Task<List<string>> AnswersAboutProjectTwoAsync(World w)
    {
        var answers = new List<string>();

        foreach (var (name, @case) in CasesOnProjectTwo) answers.Add($"{name}: {await AnswerAsync(m => @case.Send(m, w))}");

        return answers;
    }

    private static World WithoutProjectTwo(World w) => w with { Project2 = Nothing, Process2 = Nothing, Step2 = Nothing, Channel2 = Nothing, Release2 = Nothing, Deployment2P = Nothing, Task2P = Nothing, VariableSet2 = Nothing, Interruption2 = Nothing };

    [Theory]
    [InlineData(Holds.WholeSpace, "projects: 1 | projects v1: 1 | groups: A,B | environments: P,S | machines: P,S | channels: 1 | variable sets: 1,L | tasks of P1: 1P,1S | events: -,1S | releases: 1 | dashboard: 1P,1S")]
    [InlineData(Holds.SpaceOwner, "projects: 1,2 | projects v1: 1,2 | groups: A,B | environments: P,S | machines: P,S | channels: 1,2 | variable sets: 1,2,L | tasks of P1: 1P,1S | events: -,1S,2P | releases: 1 | dashboard: 1P,1S,2P")]
    [InlineData(Holds.GroupB, "projects:  | projects v1:  | groups: B | environments: P,S | machines: P,S | channels:  | variable sets: L | tasks of P1: refused | events: - | releases: refused | dashboard: ")]
    [InlineData(Holds.ProjectTwoInPerson, "projects: 2 | projects v1: 2 | groups: B | environments: P,S | machines: P,S | channels: 2 | variable sets: 2,L | tasks of P1: refused | events: -,2P | releases: refused | dashboard: 2P")]
    [InlineData(Holds.ProductionOnly, "projects: 1 | projects v1: 1 | groups: A,B | environments: P | machines: P | channels: 1 | variable sets: 1,L | tasks of P1: 1P | events: - | releases: 1 | dashboard: 1P")]
    [InlineData(Holds.NoProjectLeftInPerson, "projects:  | projects v1:  | groups:  | environments: P,S | machines: P,S | channels:  | variable sets: L | tasks of P1: refused | events: - | releases: refused | dashboard: ")]
    public async Task PrivateProject_IsLeftOutOfEveryList_ForThoseItIsHiddenFrom(Holds holds, string expected)
    {
        var w = await SeedAsync();
        await SetAccessAsync(w.Project2, ProjectAccess.Private);
        await GiveAsync(holds, w);

        (await ListsAsync(w)).ShouldBe(expected);
    }

    // Project 2 is open. A member of the space sees it, its releases and deployments; a person who was only given another project does not.
    [Theory]
    [InlineData(Holds.MembershipOnly, Allowed, "2")]
    [InlineData(Holds.ProjectOneInPerson, Refused, "1")]
    [InlineData(Holds.WholeSpace, Allowed, "1,2")]
    [InlineData(Holds.CreateOnly, Allowed, "2")]
    public async Task OpenProject_IsSeenByEveryMemberOfTheSpace(Holds holds, string answer, string projects)
    {
        var w = await SeedAsync();
        await SetAccessAsync(w.Project2, ProjectAccess.Open);
        await GiveAsync(holds, w);

        (await AnswerAsync(m => Cases["Project P2"].Send(m, w))).ShouldBe(answer);
        (await AnswerAsync(m => Cases["Release of P2"].Send(m, w))).ShouldBe(answer);
        (await ListsAsync(w)).ShouldStartWith($"projects: {projects} | projects v1: {projects} |");

        if (holds == Holds.WholeSpace) return;

        (await AnswerAsync(m => Cases["Variable set of P2"].Send(m, w))).ShouldBe(Refused, "seeing an open project does not show its variables");
        (await AnswerAsync(m => m.RequestAsync<GetReleaseVariableSnapshotRequest, GetReleaseVariableSnapshotResponse>(new GetReleaseVariableSnapshotRequest { SpaceId = 1, ReleaseId = w.Release2 }))).ShouldBe(Refused, "nor those of its releases");
        (await AnswerAsync(m => Cases["Deployment P2/P"].Send(m, w))).ShouldBe(Refused, "which version runs where is seen in lists; a deployment itself tells its log and what was typed in for it");
        (await AnswerAsync(m => m.RequestAsync<GetDeploymentPreviewRequest, GetDeploymentPreviewResponse>(new GetDeploymentPreviewRequest { SpaceId = 1, ReleaseId = w.Release2, EnvironmentId = w.Production }))).ShouldBe(Refused, "a preview tells servers and what a deployment asks for");
        (await AnswerAsync(m => m.RequestAsync<PreviewDeploymentRequest, PreviewDeploymentResponse>(new PreviewDeploymentRequest { SpaceId = 1, DeploymentRequestPayload = new() { ReleaseId = w.Release2, EnvironmentId = w.Production } }))).ShouldBe(Refused);
        (await AnswerAsync(m => Cases["Events of P2"].Send(m, w))).ShouldBe(Refused, "the history tells who did what with which key, and what an imported event said");
        (await AnswerAsync(m => m.RequestAsync<ListEventsRequest, ListEventsResponse>(new ListEventsRequest { SpaceId = 1, ProjectId = w.Project2 }))).ShouldBe(Refused);
        (await AnswerAsync(m => m.RequestAsync<GetDeploymentSettingsRequest, GetDeploymentSettingsResponse>(new GetDeploymentSettingsRequest { SpaceId = 1, ProjectId = w.Project2 }))).ShouldBe(Refused);
        (await AnswerAsync(m => Cases["Deploy R2 to S"].Send(m, w))).ShouldBe(Refused);
    }

    // Permissions add up: a role limited to Staging still shows only Staging of project 1, and where the open project 2 runs, which is Production. Its history needs a role on it.
    [Fact]
    public async Task OpenProject_ShowsAllItsDeployments_ToAMemberLimitedToOneEnvironment()
    {
        var w = await SeedAsync();
        await SetAccessAsync(w.Project2, ProjectAccess.Open);
        await GiveAsync(Holds.StagingOnly, w);

        (await ListsAsync(w)).ShouldBe("projects: 1,2 | projects v1: 1,2 | groups: A,B | environments: S | machines: S | channels: 1,2 | variable sets: 1,2,L | tasks of P1: 1S | events: -,1S | releases: 1 | dashboard: 1S,2P");
    }

    [Fact]
    public async Task RightToCreateProjects_ShowsNoProject()
    {
        var w = await SeedAsync();
        await GiveAsync(Holds.CreateOnly, w);

        (await ListsAsync(w)).ShouldStartWith("projects: refused | projects v1: refused | groups: refused |");
        (await AnswerAsync(m => Cases["Project P1"].Send(m, w))).ShouldBe(Refused);
    }

    [Theory]
    [InlineData(Holds.WholeSpace, InterruptionAccess.Denied)]
    [InlineData(Holds.SpaceOwner, InterruptionAccess.AdministratorOverride)]
    [InlineData(Holds.ProjectTwoInPerson, InterruptionAccess.AdministratorOverride)]
    public async Task InterruptionOfAPrivateProject_IsOverriddenOnlyByThoseWhoReachTheProject(Holds holds, InterruptionAccess expected)
    {
        var w = await SeedAsync();
        await SetAccessAsync(w.Project2, ProjectAccess.Private);
        await GiveAsync(holds, w);
        var interruption = await TeamInterruptionAsync(w.Task2P, w.Deployment2P);

        (await Run<IInterruptionAuthorizationService, InterruptionAccess>(s => s.GetAccessAsync(interruption, BuiltInRoleHolder))).ShouldBe(expected);
    }

    [Theory]
    [InlineData(Holds.ProjectOneInPerson, true)]
    [InlineData(Holds.MembershipOnly, true)]
    public async Task RoleInPerson_LetsTheHolderIntoTheSpace(Holds holds, bool expected)
    {
        var w = await SeedAsync();
        await GiveAsync(holds, w);

        (await Run<ISpaceMembershipResolver, bool>(r => r.IsMemberAsync(BuiltInRoleHolder, 1))).ShouldBe(expected);
        (await Run<ISpaceMembershipResolver, bool>(r => r.IsMemberAsync(BuiltInRoleHolder, 2))).ShouldBeFalse();
    }

    [Fact]
    public async Task EditingAProject_LeavesItsAccessAsItWas()
    {
        var w = await SeedAsync();
        await SetAccessAsync(w.Project2, ProjectAccess.Private);
        var project = (await AsAsync(Caller.Internal, m => m.RequestAsync<GetProjectRequest, GetProjectResponse>(new GetProjectRequest { SpaceId = 1, Id = w.Project2 }))).Data;

        await AsAsync(Caller.Internal, m => m.SendAsync<UpdateProjectCommand, UpdateProjectResponse>(new UpdateProjectCommand { Id = w.Project2, Project = new CreateOrUpdateProjectModel { Name = "Renamed", Slug = project.Slug, ProjectGroupId = project.ProjectGroupId, LifecycleId = project.LifecycleId, SpaceId = 1, Json = "{}" } }));

        (await Run<SquidDbContext, string>(db => db.Set<Project>().Where(p => p.Id == w.Project2).Select(p => p.Name).SingleAsync())).ShouldBe("Renamed");
        (await AccessOfAsync(w.Project2)).ShouldBe(ProjectAccess.Private);
    }

    // Two people save at once: one edits the project they read a moment ago, the other has made it private since.
    [Fact]
    public async Task SavingAProjectReadBefore_LeavesTheAccessSetSince()
    {
        var w = await SeedAsync();
        var readBefore = await Run<SquidDbContext, Project>(db => db.Set<Project>().AsNoTracking().SingleAsync(p => p.Id == w.Project2));
        await SetAccessAsync(w.Project2, ProjectAccess.Private);

        await Run<IProjectDataProvider>(p => p.UpdateProjectAsync(readBefore));

        (await AccessOfAsync(w.Project2)).ShouldBe(ProjectAccess.Private);
    }

    // Somebody deletes the project they read a moment ago, somebody else has made it private since: it stays private.
    [Fact]
    public async Task DeletingAProjectReadBefore_LeavesTheAccessSetSince()
    {
        var w = await SeedAsync();
        await GiveAsync(Holds.WholeSpace, w);
        var readBefore = await Run<SquidDbContext, Project>(db => db.Set<Project>().AsNoTracking().SingleAsync(p => p.Id == w.Project2));
        await SetAccessAsync(w.Project2, ProjectAccess.Private);

        await Run<IProjectDataProvider>(p => p.DeleteProjectsAsync([readBefore]));

        (await AnswersAboutWhatStaysAsync(w)).ShouldBe([Missing, Missing, Refused]);
    }

    // The access setting stays when the project goes, so what the project leaves is reached by those who reached it before, and by nobody else.
    [Theory]
    [MemberData(nameof(DeletedProjects))]
    public async Task DeletingAProject_ChangesNobodysViewOfWhatItLeaves(ProjectAccess access, Holds holds, string release, string deployment, string task)
    {
        var w = await SeedAsync();
        await SetAccessAsync(w.Project2, access);
        await GiveAsync(holds, w);
        var (answers, lists) = (await AnswersAboutWhatStaysAsync(w), await WhatStaysInListsAsync(w));

        await AsAsync(Caller.Internal, m => m.SendAsync<DeleteProjectsCommand, DeleteProjectsResponse>(new DeleteProjectsCommand { Ids = [w.Project2] }));

        answers.ShouldBe([release, deployment, task]);
        (await AnswersAboutWhatStaysAsync(w)).ShouldBe(answers);
        (await WhatStaysInListsAsync(w)).ShouldBe(lists);
    }

    // A task that does not exist is refused to these people as well: nothing says in which space it would be.
    public static TheoryData<ProjectAccess, Holds, string, string, string> DeletedProjects => new()
    {
        { ProjectAccess.Private, Holds.SpaceOwner, Allowed, Allowed, Allowed },
        { ProjectAccess.Private, Holds.ProjectTwoInPerson, Allowed, Allowed, Allowed },
        { ProjectAccess.Private, Holds.WholeSpace, Missing, Missing, Refused },
        { ProjectAccess.Private, Holds.WholeSpaceInPerson, Missing, Missing, Refused },
        { ProjectAccess.Private, Holds.ProductionOnly, Missing, Missing, Refused },
        { ProjectAccess.Private, Holds.ProjectOneInPerson, Missing, Missing, Refused },
        { ProjectAccess.Private, Holds.MembershipOnly, Refused, Refused, Refused },
        { ProjectAccess.Open, Holds.MembershipOnly, Allowed, Refused, Refused },
        { ProjectAccess.Open, Holds.ProjectOneInPerson, Refused, Refused, Refused },
        { ProjectAccess.Open, Holds.StagingOnly, Allowed, Refused, Refused },
        { ProjectAccess.Open, Holds.WholeSpace, Allowed, Allowed, Allowed },
        { ProjectAccess.FollowsSpace, Holds.WholeSpace, Allowed, Allowed, Allowed },
        { ProjectAccess.FollowsSpace, Holds.ProjectOneInPerson, Refused, Refused, Refused },
        { ProjectAccess.FollowsSpace, Holds.MembershipOnly, Refused, Refused, Refused }
    };

    private async Task<List<string>> AnswersAboutWhatStaysAsync(World w) => [await AnswerAsync(m => Cases["Release of P2"].Send(m, w)), await AnswerAsync(m => Cases["Deployment P2/P"].Send(m, w)), await AnswerAsync(m => Cases["Task P2/P"].Send(m, w))];

    private async Task<string> WhatStaysInListsAsync(World w) => string.Join(" | ",
    [
        await SeenAsync<GetReleasesRequest, GetReleasesResponse>("releases", new() { SpaceId = 1, ProjectId = w.Project2, PageIndex = 1, PageSize = 50 }, r => r.Data.Releases.Select(x => $"{x.Id}")),
        await SeenAsync<GetServerTaskListRequest, GetServerTaskListResponse>("tasks", new() { ProjectId = w.Project2, PageIndex = 1, PageSize = 50 }, r => r.Data.Items.Select(t => $"{t.Id}")),
        await SeenAsync<GetEventsRequest, GetEventsResponse>("events", new() { SpaceId = 1, Take = 50 }, r => r.Data.Events.Where(e => e.Id == w.Event2P).Select(e => $"{e.Id}"))
    ]);

    private static IEnumerable<KeyValuePair<string, (string Expected, Func<IMediator, World, Task> Send)>> CasesOnProjectTwo => Cases.Where(c => (c.Key.Contains("P2", StringComparison.Ordinal) && !c.Key.Contains("P1", StringComparison.Ordinal)) || c.Key.StartsWith("Deploy R2", StringComparison.Ordinal)).OrderByDescending(c => IsRead(c.Key));

    private async Task<string> AnswerAsync(Func<IMediator, Task> send)
    {
        try
        {
            return await IsDeniedAsync(HolderScope, send) ? Refused : Allowed;
        }
        catch (PrivateProjectException)
        {
            return Missing;
        }
    }

    private async Task SetAccessAsync(int projectId, ProjectAccess access)
    {
        if (access != ProjectAccess.FollowsSpace) await Run<SquidDbContext>(db => AddAsync(db, new ProjectAccessSetting { ProjectId = projectId, SpaceId = 1, Access = access }));
    }

    private Task<ProjectAccess> AccessOfAsync(int projectId) => Run<SquidDbContext, ProjectAccess>(db => db.Set<ProjectAccessSetting>().Where(a => a.ProjectId == projectId).Select(a => a.Access).SingleAsync());

    private async Task GiveAsync(Holds holds, World w)
    {
        await Run<ILifetimeScope>(scope => new BuiltInRoleSeeder().SeedAsync(scope));

        await Run<ITeamDataProvider, IUserRoleDataProvider, IScopedUserRoleDataProvider, SquidDbContext>(async (teams, roles, scopedRoles, db) =>
        {
            var everything = await roles.GetByNameAsync("Everything but system administration");
            var owner = await roles.GetByNameAsync(BuiltInRoles.SpaceOwner.Name);
            var other = await RoleWithAsync(roles, holds == Holds.CreateOnly ? Permission.ProjectCreate : Permission.FeedView);
            var inPerson = holds is Holds.ProjectTwoInPerson or Holds.ProjectOneInPerson or Holds.NoProjectLeftInPerson or Holds.WholeSpaceInPerson;
            var team = new Team { Name = "holders", SpaceId = 1 };

            await AddAsync(db, new UserAccount { Id = BuiltInRoleHolder, UserName = "holder", NormalizedUserName = "HOLDER", DisplayName = "Holder", PasswordHash = "unused" });
            await teams.AddAsync(team);

            if (!inPerson) await teams.AddMemberAsync(new TeamMember { TeamId = team.Id, UserId = BuiltInRoleHolder });

            var role = holds switch { Holds.SpaceOwner => owner, Holds.MembershipOnly or Holds.CreateOnly => other, _ => everything };
            var held = new ScopedUserRole { TeamId = inPerson ? null : team.Id, UserId = inPerson ? BuiltInRoleHolder : null, UserRoleId = role.Id, SpaceId = 1, LimitedToProjects = inPerson && holds != Holds.WholeSpaceInPerson };
            await scopedRoles.AddAsync(held);

            if (holds == Holds.GroupB) await scopedRoles.SetProjectGroupScopeAsync(held.Id, [w.GroupB]);
            if (holds == Holds.ProductionOnly) await scopedRoles.SetEnvironmentScopeAsync(held.Id, [w.Production]);
            if (holds == Holds.StagingOnly) await scopedRoles.SetEnvironmentScopeAsync(held.Id, [w.Staging]);
            if (holds == Holds.ProjectOneInPerson) await scopedRoles.SetProjectScopeAsync(held.Id, [w.Project1]);
            if (holds == Holds.ProjectTwoInPerson) await scopedRoles.SetProjectScopeAsync(held.Id, [w.Project2]);
        });
    }

    private static async Task<UserRole> RoleWithAsync(IUserRoleDataProvider roles, Permission permission)
    {
        var role = new UserRole { Name = $"Only {permission}", IsBuiltIn = false };

        await roles.AddAsync(role);
        await roles.SetPermissionsAsync(role.Id, [permission.ToString()]);

        return role;
    }
}
