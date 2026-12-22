using Mediator.Net;
using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Authorization;
using Squid.Core.Services.Authorization.Exceptions;
using Squid.Core.Services.DataSeeding;
using Squid.Core.Services.Identity;
using Squid.IntegrationTests.Helpers;
using Squid.Message.Commands.Authorization;
using Squid.Message.Commands.Spaces;
using Squid.Message.Commands.Teams;
using Squid.Message.Enums;

namespace Squid.IntegrationTests.Services.Authorization;

/// <summary>
/// Nobody gives more than they hold, through the real mediator pipeline on real Postgres, for every way a person comes to hold a role: a role given to a team, a wider scope, a new member of a
/// team, the owners of a space, and permissions added to a role that is already held. A refusal writes nothing; who holds enough gives as before.
/// </summary>
public partial class RoleGivingIntegrationTests : IntegrationTestBase<RoleGivingIntegrationTests>
{
    public enum Person
    {
        Administrator,
        SpaceOwner,
        /// <summary>Manages teams and views projects in the whole space.</summary>
        TeamManager,
        /// <summary>The same, on project 1 only.</summary>
        TeamManagerOfProjectOne,
        /// <summary>The same, on group 1 only, which project 1 is in.</summary>
        TeamManagerOfGroupOne,
        /// <summary>The same, in Staging only.</summary>
        TeamManagerOfStaging,
        /// <summary>Holds every permission a space owner holds, through a custom role.</summary>
        LikeAnOwner,
        SystemTeamManager,
        SpaceEditor,
        /// <summary>Edits spaces, and owns the other space.</summary>
        SpaceEditorWhoOwns,
        RoleEditor,
        /// <summary>Edits roles, and views and deploys everywhere.</summary>
        RoleEditorWhoDeploys,
        /// <summary>Holds nothing until a test gives it something.</summary>
        Somebody
    }

    private sealed record World(int Main, int Other, int Group1, int Group2, int Project1, int Project2, int Staging, int Production, Dictionary<string, int> Roles, Dictionary<string, int> Teams, Dictionary<string, int> Assignments);

    private const int Newcomer = 7900;
    private const string Kept = "keep the scope of a deployer";
    private const string NamedTwice = "name the project of a deployer twice";

    public RoleGivingIntegrationTests() : base("RoleGiving", "squid_it_role_giving")
    {
    }

    private static readonly Dictionary<string, Func<IMediator, World, Task>> Changes = new()
    {
        ["give the owner role to a team"] = (m, w) => AssignAsync(m, w, "plain", "Space Owner"),
        ["give a role with one more permission"] = (m, w) => AssignAsync(m, w, "plain", "deploys"),
        ["give a role held"] = (m, w) => AssignAsync(m, w, "plain", "views"),
        ["give a role held, on project 1"] = (m, w) => AssignLimitedAsync(m, w, "views", [w.Project1]),
        ["give a role held, on project 2"] = (m, w) => AssignLimitedAsync(m, w, "views", [w.Project2]),
        ["give a role held, on a project that does not exist"] = (m, w) => AssignLimitedAsync(m, w, "views", [987654]),
        ["give a role held, on group 1"] = (m, w) => AssignLimitedAsync(m, w, "views", groups: [w.Group1]),
        ["give a role held, in Staging"] = (m, w) => AssignLimitedAsync(m, w, "views", environments: [w.Staging]),
        ["give a role with one more permission, on project 1"] = (m, w) => AssignLimitedAsync(m, w, "deploys", [w.Project1]),
        ["give the owner role, on project 1"] = (m, w) => AssignLimitedAsync(m, w, "Space Owner", [w.Project1]),
        ["narrow a viewer to a project that does not exist"] = (m, w) => ScopeAsync(m, w, "viewers", [987654]),
        ["limit a system team's viewers to a project that does not exist"] = (m, w) => ScopeAsync(m, w, "system viewers", spaceId: null, projects: [987654]),
        ["limit a system team's viewers to project 2"] = (m, w) => ScopeAsync(m, w, "system viewers", spaceId: null, projects: [w.Project2]),
        ["give a role of one's own to a system team everywhere"] = (m, w) => m.SendAsync<AssignRoleToTeamCommand, AssignRoleToTeamResponse>(new AssignRoleToTeamCommand { TeamId = w.Teams["system"], UserRoleId = w.Roles["manages teams"] }),
        ["give a system team the owner role in the space"] = (m, w) => m.SendAsync<AssignRoleToTeamCommand, AssignRoleToTeamResponse>(new AssignRoleToTeamCommand { SpaceId = w.Main, TeamId = w.Teams["system"], UserRoleId = w.Roles["Space Owner"] }),
        ["join the owners"] = (m, w) => JoinAsync(m, w, "owners"),
        ["join the administrators"] = (m, w) => JoinAsync(m, w, "Squid Administrators", null),
        ["join a team without a role"] = (m, w) => JoinAsync(m, w, "plain"),
        ["join a team that views"] = (m, w) => JoinAsync(m, w, "viewers"),
        ["join a team that views project 1"] = (m, w) => JoinAsync(m, w, "viewers of project 1"),
        ["join a team that views project 2"] = (m, w) => JoinAsync(m, w, "viewers of project 2"),
        ["join a team that views, and deploys project 1"] = (m, w) => JoinAsync(m, w, "viewers who deploy project 1"),
        ["join a team that views Staging"] = (m, w) => JoinAsync(m, w, "viewers of Staging"),
        ["clear the scope of a deployer"] = (m, w) => ScopeAsync(m, w, "deployers of project 1"),
        ["clear the scope of a viewer"] = (m, w) => ScopeAsync(m, w, "viewers of project 1"),
        ["add a project to a deployer"] = (m, w) => ScopeAsync(m, w, "deployers of project 1", [w.Project1, w.Project2]),
        ["move a deployer to another project"] = (m, w) => ScopeAsync(m, w, "deployers of project 1", [w.Project2]),
        ["widen a deployer to the group"] = (m, w) => ScopeAsync(m, w, "deployers of project 1", [w.Project1], groups: [w.Group1]),
        ["narrow a deployer to Staging"] = (m, w) => ScopeAsync(m, w, "deployers of project 1", [w.Project1], [w.Staging]),
        ["narrow a deployer of the group to its project"] = (m, w) => ScopeAsync(m, w, "deployers of group 1", [w.Project1]),
        ["narrow a viewer to project 2"] = (m, w) => ScopeAsync(m, w, "viewers", [w.Project2]),
        ["narrow the owners to project 2"] = (m, w) => ScopeAsync(m, w, "owners", [w.Project2]),
        [NamedTwice] = (m, w) => ScopeAsync(m, w, "deployers of project 1", [w.Project1, w.Project1]),
        [Kept] = (m, w) => ScopeAsync(m, w, "deployers of project 1", [w.Project1]),
        ["make a team the owners of the space"] = (m, w) => m.SendAsync<UpdateSpaceCommand, UpdateSpaceResponse>(SpaceUpdate(w.Other, "other", teams: [w.Teams["system"]])),
        ["make a person an owner of the space"] = (m, w) => m.SendAsync<UpdateSpaceCommand, UpdateSpaceResponse>(SpaceUpdate(w.Other, "other", users: [Newcomer])),
        ["make a person an owner of the default space"] = (m, w) => m.SendAsync<UpdateSpaceCommand, UpdateSpaceResponse>(SpaceUpdate(w.Main, "main", users: [Newcomer, IdOf(Person.Administrator)])),
        ["rename a space"] = (m, w) => m.SendAsync<UpdateSpaceCommand, UpdateSpaceResponse>(SpaceUpdate(w.Other, "renamed")),
        ["rename a space and keep its owners"] = (m, w) => m.SendAsync<UpdateSpaceCommand, UpdateSpaceResponse>(SpaceUpdate(w.Main, "renamed", teams: [w.Teams["owners"], w.Teams[$"team of {Person.SpaceOwner}"]], users: [IdOf(Person.Administrator)])),
        ["add deploying to a role others hold"] = (m, w) => RoleAsync(m, w, "views", Permission.ProjectView, Permission.DeploymentCreate),
        ["add a permission to a role others hold"] = (m, w) => RoleAsync(m, w, "views", Permission.ProjectView, Permission.ProjectDelete),
        ["add a system permission to a role others hold"] = (m, w) => RoleAsync(m, w, "manages teams", Permission.TeamView, Permission.TeamEdit, Permission.AdministerSystem),
        ["add a permission to a role nobody holds"] = (m, w) => RoleAsync(m, w, "held by nobody", Permission.ProjectView, Permission.ProjectDelete),
        ["take a permission from a role others hold"] = (m, w) => RoleAsync(m, w, "views and deploys", Permission.ProjectView)
    };

    public static TheoryData<Person, string> TooMuch => new()
    {
        { Person.TeamManager, "give the owner role to a team" },
        { Person.TeamManager, "give a role with one more permission" },
        { Person.TeamManager, "give a role with one more permission, on project 1" },
        { Person.TeamManager, "give the owner role, on project 1" },
        { Person.TeamManagerOfProjectOne, "give a role held, on project 2" },
        { Person.TeamManagerOfProjectOne, "give a role held, on group 1" },
        { Person.TeamManagerOfProjectOne, "give a role held, in Staging" },
        { Person.TeamManagerOfStaging, "give a role held, on project 1" },
        { Person.TeamManager, "join the owners" },
        { Person.TeamManager, "clear the scope of a deployer" },
        { Person.TeamManager, "add a project to a deployer" },
        { Person.TeamManager, "move a deployer to another project" },
        { Person.TeamManager, "widen a deployer to the group" },
        { Person.TeamManagerOfProjectOne, "give a role held" },
        { Person.TeamManagerOfProjectOne, "join a team that views" },
        { Person.TeamManagerOfProjectOne, "join a team that views Staging" },
        { Person.TeamManagerOfProjectOne, "clear the scope of a viewer" },
        { Person.TeamManager, "join a team that views, and deploys project 1" },
        { Person.TeamManagerOfGroupOne, "join a team that views project 2" },
        { Person.TeamManagerOfGroupOne, "join a team that views" },
        { Person.TeamManagerOfStaging, "give a role held" },
        { Person.TeamManagerOfStaging, "join a team that views" },
        { Person.TeamManagerOfStaging, "join a team that views project 1" },
        { Person.LikeAnOwner, "give the owner role to a team" },
        { Person.LikeAnOwner, "join the owners" },
        { Person.SystemTeamManager, "join the administrators" },
        { Person.SystemTeamManager, "join the owners" },
        { Person.SystemTeamManager, "give a system team the owner role in the space" },
        { Person.SpaceEditor, "make a team the owners of the space" },
        { Person.SpaceEditor, "make a person an owner of the space" },
        { Person.SpaceEditor, "make a person an owner of the default space" },
        { Person.RoleEditor, "add a permission to a role others hold" },
        { Person.RoleEditor, "add deploying to a role others hold" },
        { Person.RoleEditorWhoDeploys, "add a permission to a role others hold" },
        { Person.RoleEditor, "add a system permission to a role others hold" }
    };

    [Theory]
    [MemberData(nameof(TooMuch))]
    public async Task GivingMoreThanOneHolds_IsRefused_AndWritesNothing(Person person, string change)
    {
        var w = await SeedAsync();
        var before = await WhoHoldsWhatAsync();

        await Should.ThrowAsync<PermissionDeniedException>(() => SendAsync(person, m => Changes[change](m, w)));

        (await WhoHoldsWhatAsync()).ShouldBe(before);
    }

    public static TheoryData<Person, string> AsBefore => new()
    {
        { Person.TeamManager, "give a role held" },
        { Person.TeamManager, "give a role held, on project 1" },
        { Person.TeamManager, "give a role held, on a project that does not exist" },
        { Person.TeamManagerOfProjectOne, "give a role held, on project 1" },
        { Person.TeamManagerOfGroupOne, "give a role held, on project 1" },
        { Person.TeamManagerOfGroupOne, "give a role held, on group 1" },
        { Person.TeamManagerOfStaging, "give a role held, in Staging" },
        { Person.LikeAnOwner, "give the owner role, on project 1" },
        { Person.TeamManager, "join a team without a role" },
        { Person.TeamManager, "join a team that views" },
        { Person.TeamManager, "join a team that views project 1" },
        { Person.TeamManager, "clear the scope of a viewer" },
        { Person.TeamManager, "narrow a deployer to Staging" },
        { Person.TeamManager, "narrow a deployer of the group to its project" },
        { Person.TeamManager, "narrow a viewer to a project that does not exist" },
        { Person.TeamManagerOfProjectOne, "narrow a viewer to a project that does not exist" },
        { Person.SystemTeamManager, "narrow a viewer to a project that does not exist" },
        { Person.SystemTeamManager, "limit a system team's viewers to a project that does not exist" },
        { Person.TeamManager, Kept },
        { Person.TeamManager, NamedTwice },
        { Person.TeamManagerOfProjectOne, "join a team without a role" },
        { Person.TeamManagerOfProjectOne, "join a team that views project 1" },
        { Person.TeamManagerOfGroupOne, "join a team that views project 1" },
        { Person.TeamManagerOfStaging, "join a team that views Staging" },
        { Person.LikeAnOwner, "give a role with one more permission" },
        { Person.SystemTeamManager, "give a role of one's own to a system team everywhere" },
        { Person.SystemTeamManager, "join a team without a role" },
        { Person.SpaceEditor, "rename a space" },
        { Person.SpaceEditor, "rename a space and keep its owners" },
        { Person.SpaceEditorWhoOwns, "make a team the owners of the space" },
        { Person.SpaceEditorWhoOwns, "make a person an owner of the space" },
        { Person.RoleEditorWhoDeploys, "add deploying to a role others hold" },
        { Person.RoleEditor, "add a permission to a role nobody holds" },
        { Person.RoleEditor, "take a permission from a role others hold" }
    };

    [Theory]
    [MemberData(nameof(AsBefore))]
    public async Task GivingNoMoreThanOneHolds_IsAllowedAsBefore(Person person, string change)
    {
        await ShouldMakeAsync(person, change);
    }

    // What was asked for is written, not only answered; the two that change nothing leave every scope as it was.
    private async Task ShouldMakeAsync(Person person, string change)
    {
        var w = await SeedAsync();
        var before = await WhoHoldsWhatAsync();

        await Should.NotThrowAsync(() => SendAsync(person, m => Changes[change](m, w)));

        (await WhoHoldsWhatAsync() == before).ShouldBe(change is Kept or NamedTwice);
    }

    /// <summary>Project 2 is private: a role on the whole space does not reach it, so naming it gives something new, even where it narrows the role otherwise.</summary>
    [Theory]
    [InlineData(Person.TeamManager, "join a team that views", true)]
    [InlineData(Person.TeamManager, "give a role held", true)]
    [InlineData(Person.TeamManager, "narrow a viewer to project 2", false)]
    [InlineData(Person.TeamManager, "narrow a viewer to a project that does not exist", false)]    // answered as the private one, so the two cannot be told apart
    [InlineData(Person.TeamManager, "give a role held, on project 2", false)]
    [InlineData(Person.TeamManager, "give a role held, on a project that does not exist", false)]
    [InlineData(Person.TeamManager, "give a role held, on project 1", true)]
    [InlineData(Person.SpaceOwner, "give a role held, on project 2", true)]
    [InlineData(Person.SpaceOwner, "give a role held, on a project that does not exist", true)]
    [InlineData(Person.TeamManagerOfProjectOne, "narrow a viewer to project 2", false)]
    [InlineData(Person.SystemTeamManager, "narrow a viewer to project 2", false)]
    [InlineData(Person.SystemTeamManager, "narrow a viewer to a project that does not exist", false)]
    [InlineData(Person.SystemTeamManager, "limit a system team's viewers to project 2", false)]
    [InlineData(Person.SystemTeamManager, "limit a system team's viewers to a project that does not exist", false)]
    [InlineData(Person.TeamManagerOfProjectOne, "narrow a viewer to a project that does not exist", false)]
    [InlineData(Person.TeamManager, "narrow the owners to project 2", true)]
    [InlineData(Person.SpaceOwner, "narrow a viewer to project 2", true)]
    [InlineData(Person.Administrator, "narrow a viewer to project 2", true)]
    public async Task PrivateProject_IsGivenOnlyByWhoReachesIt(Person person, string change, bool allowed)
    {
        var w = await SeedAsync();
        await SetAccessAsync(w, ProjectAccess.Private);
        var before = await WhoHoldsWhatAsync();

        if (allowed) await Should.NotThrowAsync(() => SendAsync(person, m => Changes[change](m, w)));
        else await Should.ThrowAsync<PermissionDeniedException>(() => SendAsync(person, m => Changes[change](m, w)));

        (await WhoHoldsWhatAsync() == before).ShouldBe(!allowed);
    }

    [Theory]
    [InlineData(Person.TeamManager, "narrow a viewer to project 2", "narrow a viewer to a project that does not exist")]
    [InlineData(Person.SystemTeamManager, "narrow a viewer to project 2", "narrow a viewer to a project that does not exist")]
    [InlineData(Person.SystemTeamManager, "limit a system team's viewers to project 2", "limit a system team's viewers to a project that does not exist")]
    public async Task PrivateProject_AndOneThatDoesNotExist_AreRefusedInTheSameWords(Person person, string change, string sameOnNothing)
    {
        var w = await SeedAsync();
        await SetAccessAsync(w, ProjectAccess.Private);

        var hidden = await Should.ThrowAsync<PermissionDeniedException>(() => SendAsync(person, m => Changes[change](m, w)));
        var missing = await Should.ThrowAsync<PermissionDeniedException>(() => SendAsync(person, m => Changes[sameOnNothing](m, w)));

        (missing.Permission, missing.Message).ShouldBe((hidden.Permission, hidden.Message));
    }

    /// <summary>A private project counts where the role is held: in its own space, and for a role held everywhere in any space.</summary>
    [Theory]
    [InlineData("narrow a viewer to a project that does not exist", true)]
    [InlineData("limit a system team's viewers to a project that does not exist", false)]
    public async Task PrivateProjectOfAnotherSpace_CountsOnlyForARoleHeldEverywhere(string change, bool allowed)
    {
        var w = await SeedAsync();
        await Run<SquidDbContext>(async db =>
        {
            (await db.Set<Project>().SingleAsync(p => p.Id == w.Project2)).SpaceId = w.Other;
            db.Add(new ProjectAccessSetting { ProjectId = w.Project2, SpaceId = w.Other, Access = ProjectAccess.Private });
            await db.SaveChangesAsync();
        });

        if (allowed) await Should.NotThrowAsync(() => SendAsync(Person.SystemTeamManager, m => Changes[change](m, w)));
        else await Should.ThrowAsync<PermissionDeniedException>(() => SendAsync(Person.SystemTeamManager, m => Changes[change](m, w)));
    }

    /// <summary>Every member of the space sees an open project, through no role: it is nothing they could give.</summary>
    [Fact]
    public async Task OpenProject_SeenByEveryMember_IsNotTheirsToGive()
    {
        var w = await SeedAsync();
        await SetAccessAsync(w, ProjectAccess.Open);

        await Should.ThrowAsync<PermissionDeniedException>(() => SendAsync(Person.TeamManagerOfProjectOne, m => Changes["join a team that views project 2"](m, w)));
    }

    /// <summary>
    /// Two changes at once: while another one is being made, each way waits, and then decides by what is so afterwards. Here the caller loses what they hold in the meantime, so what was allowed
    /// when they asked is refused, and writes nothing.
    /// </summary>
    [Theory]
    [InlineData(Person.TeamManager, "give a role held")]
    [InlineData(Person.TeamManager, "clear the scope of a viewer")]
    [InlineData(Person.TeamManager, "give a role held, on project 1")]
    [InlineData(Person.TeamManager, "join a team that views")]
    [InlineData(Person.SpaceEditorWhoOwns, "make a person an owner of the space")]
    [InlineData(Person.RoleEditorWhoDeploys, "add deploying to a role others hold")]
    public async Task ChangeAskedForWhileAnotherIsMade_IsDecidedAfterIt(Person person, string change)
    {
        var w = await SeedAsync();
        var before = await WhoHoldsWhatAsync();
        var asked = Task.CompletedTask;

        await Run<IRepository, IRoleGivingTransaction>(async (repository, transaction) =>
        {
            await transaction.RunAsync(async () =>
            {
                asked = Task.Run(() => SendAsync(person, m => Changes[change](m, w)));
                (await Task.WhenAny(asked, Task.Delay(TimeSpan.FromSeconds(1)))).ShouldNotBe(asked, "it waits for the change being made");

                return await repository.ExecuteDeleteAsync<TeamMember>(member => member.UserId == IdOf(person));
            }, CancellationToken.None);
        });

        await Should.ThrowAsync<PermissionDeniedException>(() => asked);
        (await WhoHoldsWhatAsync()).ShouldBe(string.Join("\n", before.Split('\n').Where(line => !line.StartsWith($"member {IdOf(person)} ", StringComparison.Ordinal))));
    }

    [Fact]
    public async Task ChangeThatFailsHalfway_LeavesEverythingAsItWas()
    {
        var w = await SeedAsync();
        var before = await WhoHoldsWhatAsync();

        await Should.ThrowAsync<TimeoutException>(() => Run<IScopedUserRoleDataProvider, IRoleGivingTransaction>((roles, transaction) => transaction.RunAsync<int>(async () =>
        {
            await roles.SetProjectScopeAsync(w.Assignments["deployers of project 1"], [], CancellationToken.None);
            throw new TimeoutException();
        }, CancellationToken.None)));

        (await WhoHoldsWhatAsync()).ShouldBe(before);
    }

    /// <summary>A team that holds the role everywhere already keeps it so, also when somebody gives it again with limits.</summary>
    [Fact]
    public async Task RoleGivenWithLimits_LeavesTheAssignmentWithoutLimitsAsItWas()
    {
        var w = await SeedAsync();
        var before = await WhoHoldsWhatAsync();

        await SendAsync(Person.TeamManager, m => m.SendAsync<AssignRoleToTeamCommand, AssignRoleToTeamResponse>(new AssignRoleToTeamCommand { SpaceId = w.Main, TeamId = w.Teams["viewers"], UserRoleId = w.Roles["views"], ProjectIds = [w.Project1] }));

        var after = await WhoHoldsWhatAsync();
        after.ShouldNotBe(before);
        before.Split('\n').ShouldBeSubsetOf(after.Split('\n'));
    }

    [Fact]
    public async Task RoleGivenWithLimits_IsNotGivenWithoutThem_WhenTheLimitsCannotBeWritten()
    {
        const int refusedByTheDatabase = 987655;
        var w = await SeedAsync();
        await Run<SquidDbContext>(db => db.Database.ExecuteSqlRawAsync($"ALTER TABLE scoped_user_role_environment ADD CONSTRAINT refused_by_a_test CHECK (environment_id <> {refusedByTheDatabase})"));
        var before = await WhoHoldsWhatAsync();

        await Should.ThrowAsync<DbUpdateException>(() => SendAsync(Person.SpaceOwner, m => AssignLimitedAsync(m, w, "views", [w.Project1], [refusedByTheDatabase])));

        (await WhoHoldsWhatAsync()).ShouldBe(before);
    }

    /// <summary>A number is accepted where a permission's name is, and grants nothing: replacing it by the name gives the permission.</summary>
    [Fact]
    public async Task PermissionWrittenAsANumber_IsGivenWhenItIsReplacedByItsName()
    {
        var w = await SeedAsync();
        await Run<SquidDbContext>(async db =>
        {
            db.Add(new UserRolePermission { UserRoleId = w.Roles["views"], Permission = ((int)Permission.ProjectDelete).ToString() });
            await db.SaveChangesAsync();
        });

        await Should.ThrowAsync<PermissionDeniedException>(() => SendAsync(Person.RoleEditor, m => Changes["add a permission to a role others hold"](m, w)));
    }

    public static TheoryData<string> EveryChange => new(Changes.Keys);

    [Theory]
    [MemberData(nameof(EveryChange))]
    public Task Administrator_MakesEveryChange(string change) => ShouldMakeAsync(Person.Administrator, change);

    public static TheoryData<string> ChangesInsideTheSpace => new(Changes.Keys.Where(change => change.StartsWith("clear", StringComparison.Ordinal) || change.StartsWith("narrow", StringComparison.Ordinal) || change.Contains("deployer", StringComparison.Ordinal)
        || change is "give the owner role to a team" or "give a role with one more permission" or "give a role held" or "join the owners" || change.StartsWith("join a team", StringComparison.Ordinal)));

    [Theory]
    [MemberData(nameof(ChangesInsideTheSpace))]
    public Task SpaceOwner_MakesEveryChangeInTheirSpace(string change) => ShouldMakeAsync(Person.SpaceOwner, change);

    public static TheoryData<string> BuiltInRolesThatManageNobody => new(BuiltInRoles.All.Except([BuiltInRoles.SystemAdministrator, BuiltInRoles.SpaceOwner]).Select(role => role.Name));

    /// <summary>The other built-in roles never could make any of these changes, wherever they are held.</summary>
    [Theory]
    [MemberData(nameof(BuiltInRolesThatManageNobody))]
    public async Task EveryOtherBuiltInRole_MakesNoChange_AsBefore(string role)
    {
        var w = await SeedAsync();
        await GiveAsync(new ScopedUserRole { UserId = IdOf(Person.Somebody), UserRoleId = w.Roles[role], SpaceId = w.Main }, new ScopedUserRole { UserId = IdOf(Person.Somebody), UserRoleId = w.Roles[role] });
        var before = await WhoHoldsWhatAsync();

        foreach (var (name, change) in Changes)
            await Should.ThrowAsync<PermissionDeniedException>(() => SendAsync(Person.Somebody, m => change(m, w)), name);

        (await WhoHoldsWhatAsync()).ShouldBe(before);
    }

    /// <summary>What a team holds, and how many teams hold a role, does not change how often the database is asked.</summary>
    [Theory]
    [InlineData(Person.TeamManager, "give a role held", 0, 18)]
    [InlineData(Person.TeamManager, "give a role held", 20, 18)]
    [InlineData(Person.TeamManager, "give a role held, on project 1", 0, 21)]
    [InlineData(Person.TeamManager, "give a role held, on project 1", 20, 21)]
    [InlineData(Person.TeamManager, "join a team that views", 0, 13)]
    [InlineData(Person.TeamManager, "join a team that views", 20, 13)]
    [InlineData(Person.RoleEditorWhoDeploys, "add deploying to a role others hold", 0, 15)]
    [InlineData(Person.RoleEditorWhoDeploys, "add deploying to a role others hold", 20, 15)]
    public async Task Queries_StayTheSame_HoweverMuchIsHeld(Person person, string change, int more, int expected)
    {
        var w = await SeedAsync();
        var teams = await AddTeamsAsync(w, more);
        await GiveAsync([.. teams.Select(team => new ScopedUserRole { TeamId = team, UserRoleId = w.Roles["views"], SpaceId = w.Main }), .. teams.Select(team => new ScopedUserRole { TeamId = w.Teams["viewers"], UserRoleId = w.Roles[$"role {team}"], SpaceId = w.Main })]);

        var queries = new SqlCapture();
        await SendAsync(person, m => Changes[change](m, w), queries);

        queries.Commands.Count.ShouldBe(expected, string.Join("\n---\n", queries.Commands));
    }
}
