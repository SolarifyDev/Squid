using Mediator.Net;
using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Entities;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Authorization;
using Squid.Core.Services.DataSeeding;
using Squid.Core.Services.Identity;
using Squid.IntegrationTests.Helpers;
using Squid.Message.Commands.Authorization;
using Squid.Message.Commands.Spaces;
using Squid.Message.Commands.Teams;
using Squid.Message.Enums;
using Environment = Squid.Core.Persistence.Entities.Deployments.Environment;

namespace Squid.IntegrationTests.Services.Authorization;

public partial class RoleGivingIntegrationTests
{
    private sealed class SignedIn(int id) : ICurrentUser
    {
        public int? Id => id;
        public string Name => $"person-{id}";
        public bool IsInternal => false;
    }

    private static int IdOf(Person person) => 7800 + (int)person;

    private Task SendAsync(Person person, Func<IMediator, Task> send) => Run<IMediator>(send, builder => builder.RegisterInstance<ICurrentUser>(new SignedIn(IdOf(person))).SingleInstance());

    private async Task SendAsync(Person person, Func<IMediator, Task> send, SqlCapture queries)
    {
        var connectionString = await Run<SquidDbContext, string>(db => Task.FromResult(db.Database.GetConnectionString()));

        await Run<IMediator>(send, builder =>
        {
            queries.Registration(connectionString)(builder);
            builder.RegisterInstance<ICurrentUser>(new SignedIn(IdOf(person))).SingleInstance();
        });
    }

    private static Task AssignAsync(IMediator m, World w, string team, string role) => m.SendAsync<AssignRoleToTeamCommand, AssignRoleToTeamResponse>(new AssignRoleToTeamCommand { SpaceId = w.Main, TeamId = w.Teams[team], UserRoleId = w.Roles[role] });

    private static Task AssignLimitedAsync(IMediator m, World w, string role, List<int> projects = null, List<int> environments = null, List<int> groups = null) => m.SendAsync<AssignRoleToTeamCommand, AssignRoleToTeamResponse>(new AssignRoleToTeamCommand { SpaceId = w.Main, TeamId = w.Teams["plain"], UserRoleId = w.Roles[role], ProjectIds = projects ?? [], EnvironmentIds = environments ?? [], ProjectGroupIds = groups ?? [] });

    private static Task JoinAsync(IMediator m, World w, string team) => JoinAsync(m, w, team, w.Main);

    private static Task JoinAsync(IMediator m, World w, string team, int? spaceId) => m.SendAsync<AddTeamMemberCommand, AddTeamMemberResponse>(new AddTeamMemberCommand { SpaceId = spaceId, TeamId = w.Teams[team], UserId = Newcomer });

    private static Task ScopeAsync(IMediator m, World w, string team, List<int> projects = null, List<int> environments = null, List<int> groups = null) => ScopeAsync(m, w, team, w.Main, projects, environments, groups);

    private static Task ScopeAsync(IMediator m, World w, string team, int? spaceId, List<int> projects = null, List<int> environments = null, List<int> groups = null) => m.SendAsync<UpdateRoleScopeCommand, UpdateRoleScopeResponse>(new UpdateRoleScopeCommand { SpaceId = spaceId, TeamId = w.Teams[team], ScopedUserRoleId = w.Assignments[team], ProjectIds = projects ?? [], EnvironmentIds = environments ?? [], ProjectGroupIds = groups ?? [] });

    private static UpdateSpaceCommand SpaceUpdate(int id, string name, List<int> teams = null, List<int> users = null) => new() { Id = id, Name = name, Slug = name, Description = "", OwnerTeamIds = teams ?? [], OwnerUserIds = users ?? [] };

    private static Task RoleAsync(IMediator m, World w, string role, params Permission[] permissions) => m.SendAsync<UpdateUserRoleCommand, UpdateUserRoleResponse>(new UpdateUserRoleCommand { Id = w.Roles[role], Name = role, Permissions = permissions.Select(p => p.ToString()).ToList() });

    private Task SetAccessAsync(World w, ProjectAccess access) => Run<SquidDbContext>(async db =>
    {
        db.Add(new ProjectAccessSetting { ProjectId = w.Project2, SpaceId = w.Main, Access = access });
        await db.SaveChangesAsync();
    });

    private Task GiveAsync(params ScopedUserRole[] roles) => Run<SquidDbContext>(async db =>
    {
        db.AddRange(roles);
        await db.SaveChangesAsync();
    });

    // Each with a role of its own, which grants viewing and is held by nobody yet.
    private Task<List<int>> AddTeamsAsync(World w, int count) => Run<SquidDbContext, List<int>>(async db =>
    {
        var teams = Enumerable.Range(1, count).Select(n => new Team { Name = $"more {n}", SpaceId = w.Main }).ToList();
        db.AddRange(teams);
        await db.SaveChangesAsync();

        var roles = teams.Select(team => new UserRole { Name = $"role {team.Id}" }).ToList();
        db.AddRange(roles);
        await db.SaveChangesAsync();

        foreach (var role in roles) w.Roles[role.Name] = role.Id;
        db.AddRange(roles.Select(role => new UserRolePermission { UserRoleId = role.Id, Permission = nameof(Permission.ProjectView) }));
        await db.SaveChangesAsync();

        return teams.Select(team => team.Id).ToList();
    });

    // Everything that decides who holds what, one line each.
    private Task<string> WhoHoldsWhatAsync() => Run<SquidDbContext, string>(async db =>
    {
        var roles = (await db.Set<ScopedUserRole>().AsNoTracking().ToListAsync()).Select(r => $"role {r.Id}: team {r.TeamId} user {r.UserId} holds {r.UserRoleId} in {r.SpaceId}");
        var members = (await db.Set<TeamMember>().AsNoTracking().ToListAsync()).Select(m => $"member {m.UserId} of {m.TeamId}");
        var permissions = (await db.Set<UserRolePermission>().AsNoTracking().ToListAsync()).Select(p => $"permission {p.UserRoleId}: {p.Permission}");
        var projects = (await db.Set<ScopedUserRoleProject>().AsNoTracking().ToListAsync()).Select(s => $"scope {s.ScopedUserRoleId}: project {s.ProjectId}");
        var groups = (await db.Set<ScopedUserRoleProjectGroup>().AsNoTracking().ToListAsync()).Select(s => $"scope {s.ScopedUserRoleId}: group {s.ProjectGroupId}");
        var environments = (await db.Set<ScopedUserRoleEnvironment>().AsNoTracking().ToListAsync()).Select(s => $"scope {s.ScopedUserRoleId}: environment {s.EnvironmentId}");
        var spaces = (await db.Set<Space>().AsNoTracking().ToListAsync()).Select(s => $"space {s.Id}: {s.Name} owned by {s.OwnerTeamId}");

        return string.Join("\n", roles.Concat(members).Concat(permissions).Concat(projects).Concat(groups).Concat(environments).Concat(spaces).Order(StringComparer.Ordinal));
    });

    // The default space's owners team is the administrators team, as a seeded install has it.
    private async Task<World> SeedAsync()
    {
        await Run<ILifetimeScope>(scope => new BuiltInRoleSeeder().SeedAsync(scope));

        return await Run<ILifetimeScope, World>(async scope =>
        {
            var (repository, unitOfWork) = (scope.Resolve<IRepository>(), scope.Resolve<IUnitOfWork>());
            var builder = new TestDataBuilder(repository, unitOfWork);
            var context = new Seeding(repository, unitOfWork);

            var administrators = await context.AddAsync(new Team { Name = "Squid Administrators", SpaceId = 0, IsBuiltIn = true });
            var main = await context.AddAsync(new Space { Id = 1, Name = "main", Slug = "main", IsDefault = true, OwnerTeamId = administrators.Id });
            var other = await context.AddAsync(new Space { Id = 2, Name = "other", Slug = "other" });
            var (group1, group2) = (await builder.CreateProjectGroupAsync("group 1"), await builder.CreateProjectGroupAsync("group 2"));
            var project1 = await ProjectAsync(builder, group1.Id, "project 1");
            var project2 = await ProjectAsync(builder, group2.Id, "project 2");
            var staging = await context.AddAsync(new Environment { Name = "Staging", Slug = "staging", SpaceId = main.Id });
            var production = await context.AddAsync(new Environment { Name = "Production", Slug = "production", SpaceId = main.Id });

            var w = new World(main.Id, other.Id, group1.Id, group2.Id, project1, project2, staging.Id, production.Id, await RolesAsync(repository, context), new() { ["Squid Administrators"] = administrators.Id }, new());

            await context.AddAsync(new UserAccount { Id = Newcomer, UserName = "newcomer", NormalizedUserName = "NEWCOMER", DisplayName = "Newcomer", PasswordHash = "unused" });
            await context.AddAsync(new ScopedUserRole { TeamId = administrators.Id, UserRoleId = w.Roles["System Administrator"], SpaceId = null });
            await TeamsAsync(context, w);
            await PeopleAsync(context, w);

            return w;
        });
    }

    private static async Task<Dictionary<string, int>> RolesAsync(IRepository repository, Seeding context)
    {
        var roles = await repository.QueryNoTracking<UserRole>().ToDictionaryAsync(r => r.Name, r => r.Id);

        async Task Add(string name, params Permission[] permissions)
        {
            var role = await context.AddAsync(new UserRole { Name = name });
            foreach (var permission in permissions) await context.AddAsync(new UserRolePermission { UserRoleId = role.Id, Permission = permission.ToString() });
            roles[name] = role.Id;
        }

        await Add("views", Permission.ProjectView);
        await Add("deploys", Permission.ProjectView, Permission.DeploymentCreate);
        await Add("held by nobody", Permission.ProjectView);
        await Add("views and deploys", Permission.ProjectView, Permission.DeploymentCreate);
        await Add("manages teams", Permission.TeamView, Permission.TeamEdit);
        await Add("manages teams and views", Permission.TeamView, Permission.TeamEdit, Permission.ProjectView);
        await Add("like an owner", BuiltInRoles.SpaceOwner.Permissions.ToArray());
        await Add("edits spaces", Permission.SpaceView, Permission.SpaceEdit);
        await Add("edits roles", Permission.UserRoleView, Permission.UserRoleEdit);
        await Add("edits roles and deploys", Permission.UserRoleView, Permission.UserRoleEdit, Permission.ProjectView, Permission.DeploymentCreate);

        return roles;
    }

    private static async Task TeamsAsync(Seeding context, World w)
    {
        async Task Add(string name, string role = null, int space = 1, List<int> projects = null, List<int> groups = null, List<int> environments = null)
        {
            var team = await context.AddAsync(new Team { Name = name, SpaceId = space == 0 ? 0 : w.Main });
            w.Teams[name] = team.Id;

            if (role != null) w.Assignments[name] = await context.GiveAsync(new ScopedUserRole { TeamId = team.Id, UserRoleId = w.Roles[role], SpaceId = w.Main }, projects, groups, environments);
        }

        await Add("plain");
        await Add("system", space: 0);
        await Add("system viewers", space: 0);
        w.Assignments["system viewers"] = await context.GiveAsync(new ScopedUserRole { TeamId = w.Teams["system viewers"], UserRoleId = w.Roles["views"], SpaceId = null }, null, null, null);
        await Add("owners", "Space Owner");
        await Add("viewers", "views");
        await Add("viewers of project 1", "views", projects: [w.Project1]);
        await Add("viewers of project 2", "views", projects: [w.Project2]);
        await Add("viewers who deploy project 1", "views");
        await context.GiveAsync(new ScopedUserRole { TeamId = w.Teams["viewers who deploy project 1"], UserRoleId = w.Roles["deploys"], SpaceId = w.Main }, [w.Project1], null, null);
        await Add("viewers of Staging", "views", environments: [w.Staging]);
        await Add("deployers of project 1", "views and deploys", projects: [w.Project1]);
        await Add("deployers of group 1", "views and deploys", groups: [w.Group1]);
    }

    private static async Task PeopleAsync(Seeding context, World w)
    {
        async Task Add(Person person, string role, int? space, List<int> projects = null, List<int> environments = null, List<int> groups = null)
        {
            var team = await context.AddAsync(new Team { Name = $"team of {person}", SpaceId = space ?? 0 });

            await context.AddAsync(new UserAccount { Id = IdOf(person), UserName = $"{person}", NormalizedUserName = $"{person}".ToUpperInvariant(), DisplayName = $"{person}", PasswordHash = "unused" });
            w.Teams[$"team of {person}"] = team.Id;
            await context.AddAsync(new TeamMember { TeamId = person == Person.Administrator ? w.Teams["Squid Administrators"] : team.Id, UserId = IdOf(person) });

            if (role != null) await context.GiveAsync(new ScopedUserRole { TeamId = team.Id, UserRoleId = w.Roles[role], SpaceId = space }, projects, groups, environments);
        }

        await Add(Person.Administrator, null, null);
        await Add(Person.Somebody, null, w.Main);
        await Add(Person.SpaceOwner, "Space Owner", w.Main);
        await Add(Person.TeamManager, "manages teams and views", w.Main);
        await Add(Person.TeamManagerOfProjectOne, "manages teams and views", w.Main, projects: [w.Project1]);
        await Add(Person.TeamManagerOfGroupOne, "manages teams and views", w.Main, groups: [w.Group1]);
        await Add(Person.TeamManagerOfStaging, "manages teams and views", w.Main, environments: [w.Staging]);
        await Add(Person.LikeAnOwner, "like an owner", w.Main);
        await Add(Person.SystemTeamManager, "manages teams", null);
        await Add(Person.SpaceEditor, "edits spaces", null);
        await Add(Person.SpaceEditorWhoOwns, "edits spaces", null);
        await context.GiveAsync(new ScopedUserRole { TeamId = w.Teams[$"team of {Person.SpaceEditorWhoOwns}"], UserRoleId = w.Roles["Space Owner"], SpaceId = w.Other }, null, null, null);
        await Add(Person.RoleEditor, "edits roles", null);
        await Add(Person.RoleEditorWhoDeploys, "edits roles and deploys", null);
    }

    private static async Task<int> ProjectAsync(TestDataBuilder builder, int groupId, string name) => (await builder.CreateProjectAsync(0, 0, groupId, (await builder.CreateLifecycleAsync(name)).Id, name)).Id;

    private sealed class Seeding(IRepository repository, IUnitOfWork unitOfWork)
    {
        public async Task<T> AddAsync<T>(T entity) where T : class, IEntity
        {
            await repository.InsertAsync(entity);
            await unitOfWork.SaveChangesAsync();

            return entity;
        }

        public async Task<int> GiveAsync(ScopedUserRole role, List<int> projects, List<int> groups, List<int> environments)
        {
            await AddAsync(role);
            foreach (var id in projects ?? []) await AddAsync(new ScopedUserRoleProject { ScopedUserRoleId = role.Id, ProjectId = id });
            foreach (var id in groups ?? []) await AddAsync(new ScopedUserRoleProjectGroup { ScopedUserRoleId = role.Id, ProjectGroupId = id });
            foreach (var id in environments ?? []) await AddAsync(new ScopedUserRoleEnvironment { ScopedUserRoleId = role.Id, EnvironmentId = id });

            return role.Id;
        }
    }
}
