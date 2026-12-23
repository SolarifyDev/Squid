using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Authorization;
using Squid.Core.Services.Authorization.Exceptions;
using Squid.IntegrationTests.Helpers;
using Squid.Message.Commands.Deployments.Project;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Project;

namespace Squid.IntegrationTests.Services.Authorization;

/// <summary>
/// A project that joins a group is reached by every role limited to that group. Project 2, in group 2, is moved to group 1, whose deployers view and deploy; the person who moves it edits projects
/// in the whole space and holds what each test gives them besides.
/// </summary>
public partial class RoleGivingIntegrationTests
{
    [Theory]
    [InlineData("nothing more", false)]
    [InlineData("deploys", true)]
    [InlineData("deploys group 1", false)]    // what they hold on the new group would become theirs on the project
    [InlineData("deploys project 2", true)]
    [InlineData("deploys Staging", false)]
    public async Task ProjectJoinsAGroup_OnlyWhenWhatItsRolesGiveIsHeldOnTheProject(string held, bool allowed)
    {
        var w = await SeedMoverAsync(held);

        await ShouldMoveAsync(w, w.Group1, allowed);
    }

    /// <summary>Only what a role of the new group adds is asked for.</summary>
    [Theory]
    [InlineData("is limited to Staging", "deploys Staging", true)]
    [InlineData("is limited to Staging", "nothing more", false)]
    [InlineData("reaches the old group too", "nothing more", true)]
    [InlineData("names the project too", "nothing more", true)]
    [InlineData("is of another space", "nothing more", true)]
    [InlineData("is held everywhere", "nothing more", false)]
    [InlineData("is held by a person", "nothing more", false)]
    public async Task RoleOfTheNewGroup_CountsForWhatItAdds(string role, string held, bool allowed)
    {
        var w = await SeedMoverAsync(held);
        await Run<SquidDbContext>(async db =>
        {
            var id = w.Assignments["deployers of group 1"];
            var assignment = await db.Set<ScopedUserRole>().SingleAsync(r => r.Id == id);

            if (role == "is limited to Staging") db.Add(new ScopedUserRoleEnvironment { ScopedUserRoleId = id, EnvironmentId = w.Staging });
            if (role == "reaches the old group too") db.Add(new ScopedUserRoleProjectGroup { ScopedUserRoleId = id, ProjectGroupId = w.Group2 });
            if (role == "names the project too") db.Add(new ScopedUserRoleProject { ScopedUserRoleId = id, ProjectId = w.Project2 });
            if (role == "is of another space") assignment.SpaceId = w.Other;
            if (role == "is held everywhere") assignment.SpaceId = null;
            if (role == "is held by a person") (assignment.TeamId, assignment.UserId) = (null, Newcomer);

            await db.SaveChangesAsync();
        });

        await ShouldMoveAsync(w, w.Group1, allowed);
    }

    [Theory]
    [InlineData(Person.SpaceOwner)]
    [InlineData(Person.Administrator)]
    public async Task WhoHoldsEverything_MovesAPrivateProject(Person person)
    {
        var w = await SeedAsync();
        await SetAccessAsync(w, ProjectAccess.Private);

        await UpdateProjectAsync(person, w, w.Group1);

        (await GroupOfProjectTwoAsync(w)).ShouldBe(w.Group1);
    }

    [Fact]
    public async Task ProjectThatStaysInItsGroup_IsSaved_WhateverTheGroupGives()
    {
        var w = await SeedMoverAsync("nothing more");
        await GiveScopedAsync(w, "deploys", w.Teams["plain"], groups: [w.Group2]);

        await UpdateProjectAsync(Person.Somebody, w, w.Group2, "renamed");

        (await Run<SquidDbContext, string>(db => db.Set<Project>().Where(p => p.Id == w.Project2).Select(p => p.Name).SingleAsync())).ShouldBe("renamed");
    }

    [Fact]
    public async Task ProjectMovedWhileARoleIsGiven_IsDecidedAfterIt()
    {
        var w = await SeedMoverAsync("deploys");
        var asked = Task.CompletedTask;

        await Run<IRepository, IRoleGivingTransaction>((repository, transaction) => transaction.RunAsync(async () =>
        {
            asked = Task.Run(() => UpdateProjectAsync(Person.Somebody, w, w.Group1));
            (await Task.WhenAny(asked, Task.Delay(TimeSpan.FromSeconds(1)))).ShouldNotBe(asked, "it waits for the change being made");

            return await repository.ExecuteDeleteAsync<ScopedUserRole>(r => r.UserId == IdOf(Person.Somebody) && r.UserRoleId == w.Roles["deploys"]);
        }, CancellationToken.None));

        await Should.ThrowAsync<PermissionDeniedException>(() => asked);
        (await GroupOfProjectTwoAsync(w)).ShouldBe(w.Group2);
    }

    [Theory]
    [InlineData(false, 0, 12)]   // saved as before: nothing is asked about roles
    [InlineData(true, 0, 22)]
    [InlineData(true, 20, 22)]
    public async Task Moving_AsksTheSameNumberOfTimes_HoweverManyRolesTheGroupHas(bool moves, int more, int expected)
    {
        var w = await SeedMoverAsync("deploys");
        foreach (var team in await AddTeamsAsync(w, more)) await GiveScopedAsync(w, "deploys", team, groups: [w.Group1]);

        var queries = new SqlCapture();
        await UpdateProjectAsync(Person.Somebody, w, moves ? w.Group1 : w.Group2, queries: queries);

        queries.Commands.Count.ShouldBe(expected, string.Join("\n---\n", queries.Commands));
    }

    private async Task<World> SeedMoverAsync(string held)
    {
        var w = await SeedAsync();

        await Run<SquidDbContext>(async db =>
        {
            var role = new UserRole { Name = "edits projects" };
            db.Add(role);
            await db.SaveChangesAsync();

            w.Roles[role.Name] = role.Id;
            db.AddRange(new[] { Permission.ProjectView, Permission.ProjectEdit }.Select(p => new UserRolePermission { UserRoleId = role.Id, Permission = p.ToString() }));
            await db.SaveChangesAsync();

            var team = w.Teams[$"team of {Person.TeamManagerOfGroupOne}"];
            await db.Set<ScopedUserRole>().Where(r => r.TeamId == team).ExecuteDeleteAsync();   // leaves the deployers alone on group 1
        });

        await GiveAsync(new ScopedUserRole { UserId = IdOf(Person.Somebody), UserRoleId = w.Roles["edits projects"], SpaceId = w.Main });

        if (held == "deploys") await GiveScopedAsync(w, "deploys");
        if (held == "deploys group 1") await GiveScopedAsync(w, "deploys", groups: [w.Group1]);
        if (held == "deploys project 2") await GiveScopedAsync(w, "deploys", projects: [w.Project2]);
        if (held == "deploys Staging") await GiveScopedAsync(w, "deploys", environments: [w.Staging]);

        return w;
    }

    // To the team, or to the person who moves the project when no team is named.
    private Task GiveScopedAsync(World w, string role, int? team = null, List<int> projects = null, List<int> groups = null, List<int> environments = null) => Run<IRepository, IUnitOfWork>((repository, unitOfWork) => new Seeding(repository, unitOfWork).GiveAsync(new ScopedUserRole { TeamId = team, UserId = team == null ? IdOf(Person.Somebody) : null, UserRoleId = w.Roles[role], SpaceId = w.Main }, projects, groups, environments));

    private async Task UpdateProjectAsync(Person person, World w, int groupId, string name = "project 2", SqlCapture queries = null)
    {
        var lifecycle = await Run<SquidDbContext, int>(db => db.Set<Project>().Where(p => p.Id == w.Project2).Select(p => p.LifecycleId).SingleAsync());

        await SendAsync(person, m => m.SendAsync<UpdateProjectCommand, UpdateProjectResponse>(new UpdateProjectCommand { Id = w.Project2, Project = new CreateOrUpdateProjectModel { Name = name, Slug = "project-2", ProjectGroupId = groupId, LifecycleId = lifecycle, SpaceId = w.Main, Json = "" } }), queries ?? new SqlCapture());
    }

    private async Task ShouldMoveAsync(World w, int groupId, bool allowed)
    {
        var before = await WhoHoldsWhatAsync();

        if (allowed) await Should.NotThrowAsync(() => UpdateProjectAsync(Person.Somebody, w, groupId));
        else await Should.ThrowAsync<PermissionDeniedException>(() => UpdateProjectAsync(Person.Somebody, w, groupId));

        (await GroupOfProjectTwoAsync(w)).ShouldBe(allowed ? groupId : w.Group2);
        (await WhoHoldsWhatAsync()).ShouldBe(before);
    }

    private Task<int> GroupOfProjectTwoAsync(World w) => Run<SquidDbContext, int>(db => db.Set<Project>().Where(p => p.Id == w.Project2).Select(p => p.ProjectGroupId).SingleAsync());
}
