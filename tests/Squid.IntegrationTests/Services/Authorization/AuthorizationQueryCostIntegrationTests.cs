using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Authorization;
using Squid.Core.Services.Authorization.Scopes;
using Squid.Core.Services.DataSeeding;
using Squid.Core.Services.Events;
using Squid.Core.Services.Identity;
using Squid.Core.Services.Teams;
using Squid.IntegrationTests.Helpers;
using Squid.Message.Commands.Deployments.Channel;
using Squid.Message.Commands.Deployments.ExternalFeed;
using Squid.Message.Commands.Deployments.ProjectGroup;
using Squid.Message.Enums;
using Squid.Message.Requests.Account;
using Squid.Message.Requests.Deployments.Project;
using Squid.Message.Requests.Deployments.ProjectGroup;
using Squid.Message.Requests.Deployments.ServerTask;

namespace Squid.IntegrationTests.Services.Authorization;

/// <summary>
/// What role scopes cost per request, counted on the REAL mediator pipeline over REAL Postgres with an EF command interceptor. Every SQL
/// command is classified: authorization (team / role / permission / scope tables), scope resolution (tagged resource-scope-resolver) and
/// list visibility (tagged resource-scope-visibility). Before scopes were enforced, a message with one [RequiresPermission] cost exactly
/// 3 authorization commands (the caller's teams, their roles, the role's permissions) and nothing else; that is the baseline asserted.
/// Project access (tagged resource-scope-project-access) adds one read of a table that is empty until a project is made private or open.
/// </summary>
public class AuthorizationQueryCostIntegrationTests : IntegrationTestBase<AuthorizationQueryCostIntegrationTests>
{
    public enum Caller { SystemAdministrator, Unrestricted, WithoutPermission, ProjectScoped, EnvironmentScoped, SpaceUnrestricted, InTwoSpaces }

    public enum Cache { Cold, Warm }

    public enum Request { ScopedCommand, PolledRead, FilteredList, SpaceOnlyCommand, Summaries, GroupRead, GroupChange }

    private const int BaselineAuthorizationCommands = 3;

    private sealed record World(int Project1, int Channel1, int Task1, int Staging, int Feed1, int Group1);

    public AuthorizationQueryCostIntegrationTests() : base("AuthorizationQueryCost", "squid_it_authorization_query_cost")
    {
    }

    // Resolver commands: a system administrator never resolves; every other caller holding the permission needs the resources' space, which
    // a cold cache reads with the one resolver query a restricted caller already ran (it now also returns the space), and a warm cache
    // answers without a query. Restricted callers still read placements (scopes can change); a kind that only belongs to a space has none to
    // read, so it costs every caller nothing on a warm cache. Lists declare no resource and resolve nothing.
    [Theory]
    [InlineData(Caller.SystemAdministrator, Request.ScopedCommand, Cache.Cold, 0, 0)]
    [InlineData(Caller.SystemAdministrator, Request.ScopedCommand, Cache.Warm, 0, 0)]
    [InlineData(Caller.SystemAdministrator, Request.PolledRead, Cache.Cold, 0, 0)]
    [InlineData(Caller.SystemAdministrator, Request.PolledRead, Cache.Warm, 0, 0)]
    [InlineData(Caller.SystemAdministrator, Request.FilteredList, Cache.Cold, 0, 0)]
    [InlineData(Caller.SystemAdministrator, Request.FilteredList, Cache.Warm, 0, 0)]
    [InlineData(Caller.Unrestricted, Request.ScopedCommand, Cache.Cold, 1, 0)]
    [InlineData(Caller.Unrestricted, Request.ScopedCommand, Cache.Warm, 0, 0)]
    [InlineData(Caller.Unrestricted, Request.PolledRead, Cache.Cold, 1, 0)]
    [InlineData(Caller.Unrestricted, Request.PolledRead, Cache.Warm, 0, 0)]
    [InlineData(Caller.Unrestricted, Request.FilteredList, Cache.Cold, 0, 0)]
    [InlineData(Caller.Unrestricted, Request.FilteredList, Cache.Warm, 0, 0)]
    [InlineData(Caller.SpaceUnrestricted, Request.ScopedCommand, Cache.Cold, 1, 0)]
    [InlineData(Caller.SpaceUnrestricted, Request.ScopedCommand, Cache.Warm, 0, 0)]
    [InlineData(Caller.SpaceUnrestricted, Request.PolledRead, Cache.Cold, 1, 0)]
    [InlineData(Caller.SpaceUnrestricted, Request.PolledRead, Cache.Warm, 0, 0)]
    [InlineData(Caller.SpaceUnrestricted, Request.FilteredList, Cache.Cold, 0, 0)]
    [InlineData(Caller.SpaceUnrestricted, Request.FilteredList, Cache.Warm, 0, 0)]
    [InlineData(Caller.WithoutPermission, Request.ScopedCommand, Cache.Cold, 0, 0)]
    [InlineData(Caller.WithoutPermission, Request.ScopedCommand, Cache.Warm, 0, 0)]
    [InlineData(Caller.WithoutPermission, Request.PolledRead, Cache.Cold, 0, 0)]
    [InlineData(Caller.WithoutPermission, Request.PolledRead, Cache.Warm, 0, 0)]
    [InlineData(Caller.WithoutPermission, Request.FilteredList, Cache.Cold, 0, 0)]
    [InlineData(Caller.WithoutPermission, Request.FilteredList, Cache.Warm, 0, 0)]
    [InlineData(Caller.ProjectScoped, Request.ScopedCommand, Cache.Cold, 1, 0)]
    [InlineData(Caller.ProjectScoped, Request.ScopedCommand, Cache.Warm, 1, 0)]
    [InlineData(Caller.ProjectScoped, Request.PolledRead, Cache.Cold, 1, 0)]
    [InlineData(Caller.ProjectScoped, Request.PolledRead, Cache.Warm, 1, 0)]
    [InlineData(Caller.ProjectScoped, Request.FilteredList, Cache.Cold, 0, 0)]
    [InlineData(Caller.ProjectScoped, Request.FilteredList, Cache.Warm, 0, 0)]
    [InlineData(Caller.EnvironmentScoped, Request.ScopedCommand, Cache.Cold, 1, 0)]
    [InlineData(Caller.EnvironmentScoped, Request.ScopedCommand, Cache.Warm, 1, 0)]
    [InlineData(Caller.EnvironmentScoped, Request.PolledRead, Cache.Cold, 1, 0)]
    [InlineData(Caller.EnvironmentScoped, Request.PolledRead, Cache.Warm, 1, 0)]
    [InlineData(Caller.EnvironmentScoped, Request.FilteredList, Cache.Cold, 0, 0)]
    [InlineData(Caller.EnvironmentScoped, Request.FilteredList, Cache.Warm, 0, 0)]
    [InlineData(Caller.SystemAdministrator, Request.SpaceOnlyCommand, Cache.Cold, 0, 0)]
    [InlineData(Caller.SystemAdministrator, Request.SpaceOnlyCommand, Cache.Warm, 0, 0)]
    [InlineData(Caller.Unrestricted, Request.SpaceOnlyCommand, Cache.Cold, 1, 0)]
    [InlineData(Caller.Unrestricted, Request.SpaceOnlyCommand, Cache.Warm, 0, 0)]
    [InlineData(Caller.SpaceUnrestricted, Request.SpaceOnlyCommand, Cache.Cold, 1, 0)]
    [InlineData(Caller.SpaceUnrestricted, Request.SpaceOnlyCommand, Cache.Warm, 0, 0)]
    [InlineData(Caller.WithoutPermission, Request.SpaceOnlyCommand, Cache.Cold, 0, 0)]
    [InlineData(Caller.WithoutPermission, Request.SpaceOnlyCommand, Cache.Warm, 0, 0)]
    [InlineData(Caller.ProjectScoped, Request.SpaceOnlyCommand, Cache.Cold, 1, 0)]
    [InlineData(Caller.ProjectScoped, Request.SpaceOnlyCommand, Cache.Warm, 0, 0)]
    [InlineData(Caller.EnvironmentScoped, Request.SpaceOnlyCommand, Cache.Cold, 1, 0)]
    [InlineData(Caller.EnvironmentScoped, Request.SpaceOnlyCommand, Cache.Warm, 0, 0)]
    public async Task Request_CostsTheBaselineAuthorizationReads_PlusOnlyWhatAScopeNeeds(Caller caller, Request request, Cache cache, int expectedResolverCommands, int expectedVisibilityCommands)
    {
        var world = await SeedAsync();
        var commands = new CountingCommands();
        var connectionString = await Run<SquidDbContext, string>(db => Task.FromResult(db.Database.GetConnectionString()));

        await Run<IResourceSpaceCache>(spaces => { spaces.Clear(); return Task.CompletedTask; });

        if (cache == Cache.Warm) await SendAsync(caller, request, world, _ => { });

        await SendAsync(caller, request, world, builder => CountCommands(builder, connectionString, commands));

        commands.Authorization.ShouldBe(BaselineAuthorizationCommands, customMessage: $"{caller} / {request} / {cache}: teams + roles-with-scopes (one query) + permissions of the one role; anything more is a per-role or per-permission reload");
        commands.Resolver.ShouldBe(expectedResolverCommands, customMessage: $"{caller} / {request} / {cache}: scope resolution must run only for a cold space cache or when every granting role is restricted");
        commands.Visibility.ShouldBe(expectedVisibilityCommands, customMessage: $"{caller} / {request} / {cache}: a list is narrowed inside its own query");
        commands.ProjectAccess.ShouldBe(caller == Caller.SystemAdministrator ? 0 : 1, customMessage: $"{caller} / {request} / {cache}: one read of which projects are private or open, and no more while none is");
    }

    [Theory]
    [InlineData(false, 0)]   // the caller's own keys: the UnlessSelf permission is waived before any authorization read
    [InlineData(true, BaselineAuthorizationCommands)]
    public async Task SelfOrPermission_WaiverAddsNoQuery_AndAnotherUserCostsTheBaseline(bool anotherUser, int expectedAuthorizationCommands)
    {
        await SeedAsync();
        var commands = new CountingCommands();
        var connectionString = await Run<SquidDbContext, string>(db => Task.FromResult(db.Database.GetConnectionString()));
        var request = new ListUserApiKeysRequest { UserId = anotherUser ? UserIdOf(Caller.WithoutPermission) : null };

        void Register(ContainerBuilder builder)
        {
            CountCommands(builder, connectionString, commands);
            builder.RegisterInstance<ICurrentUser>(new CostCaller(UserIdOf(Caller.Unrestricted))).SingleInstance();
        }

        try
        {
            await Run<IMediator>(mediator => mediator.RequestAsync<ListUserApiKeysRequest, ListUserApiKeysResponse>(request), Register);
        }
        catch (Exception)
        {
            // Only the commands issued are counted.
        }

        commands.Authorization.ShouldBe(expectedAuthorizationCommands);
        commands.Resolver.ShouldBe(0);
        commands.Visibility.ShouldBe(0);
    }

    // The projects made private or open are in the caller's space (1) or in another (2), where they must not cost a role held in space 1 anything.
    [Theory]
    [InlineData(Caller.SystemAdministrator, Request.PolledRead, 1, 0, 0)]
    [InlineData(Caller.SpaceUnrestricted, Request.PolledRead, 1, 1, 2)]
    [InlineData(Caller.SpaceUnrestricted, Request.PolledRead, 2, 0, 1)]
    [InlineData(Caller.SpaceUnrestricted, Request.FilteredList, 1, 0, 1)]
    [InlineData(Caller.SpaceUnrestricted, Request.FilteredList, 2, 0, 1)]
    [InlineData(Caller.SpaceUnrestricted, Request.SpaceOnlyCommand, 1, 0, 1)]
    [InlineData(Caller.SpaceUnrestricted, Request.SpaceOnlyCommand, 2, 0, 1)]
    [InlineData(Caller.ProjectScoped, Request.PolledRead, 1, 1, 2)]
    [InlineData(Caller.EnvironmentScoped, Request.PolledRead, 1, 1, 2)]
    [InlineData(Caller.InTwoSpaces, Request.PolledRead, 1, 1, 2)]
    [InlineData(Caller.InTwoSpaces, Request.PolledRead, 2, 0, 1)]        // what is asked about is in space 1, so nothing more is read for it
    [InlineData(Caller.SpaceUnrestricted, Request.GroupRead, 1, 1, 1)]   // whose role reaches the group already: whether it holds an open project is not asked
    [InlineData(Caller.SpaceUnrestricted, Request.GroupRead, 2, 0, 1)]
    [InlineData(Caller.ProjectScoped, Request.GroupRead, 1, 1, 2)]       // who sees open projects as a member: one more, whether the group holds one
    [InlineData(Caller.SpaceUnrestricted, Request.GroupChange, 1, 1, 1)]
    [InlineData(Caller.Unrestricted, Request.PolledRead, 2, 1, 2)]       // held in every space, so in that one too
    public async Task PrivateAndOpenProjects_CostOnlyThoseWhoMeetThem_HoweverManyThereAre(Caller caller, Request request, int spaceId, int expectedResolverCommands, int expectedAccessCommands)
    {
        var world = await SeedAsync();

        foreach (var count in new[] { 2, 200 })
        {
            await SetAccessAsync(spaceId, count);

            var commands = await CountAsync(caller, request, world);

            commands.Authorization.ShouldBe(BaselineAuthorizationCommands, $"{count} projects");
            commands.Resolver.ShouldBe(expectedResolverCommands, $"{count} projects");
            commands.Visibility.ShouldBe(0, $"{count} projects");
            commands.ProjectAccess.ShouldBe(caller == Caller.SystemAdministrator ? 0 : expectedAccessCommands, $"{count} projects");
        }
    }

    [Theory]
    [InlineData(Caller.SystemAdministrator, 1, 0)]
    [InlineData(Caller.SpaceUnrestricted, 1, 1)]
    [InlineData(Caller.SpaceUnrestricted, 2, 0)]
    [InlineData(Caller.ProjectScoped, 1, 0)]
    public async Task ProjectSummaries_AskTheSameQueries_HoweverManyProjectsAndGroups(Caller caller, int spaceId, int more)
    {
        var world = await SeedAsync();
        var before = await CountAsync(caller, Request.Summaries, world);

        foreach (var count in new[] { 2, 200 })
        {
            await SetAccessAsync(spaceId, count);

            (await CountAsync(caller, Request.Summaries, world)).All.ShouldBe(before.All + more, $"{count} projects, each in a group of its own");
        }
    }

    private async Task<CountingCommands> CountAsync(Caller caller, Request request, World world)
    {
        var commands = new CountingCommands();
        var connectionString = await Run<SquidDbContext, string>(db => Task.FromResult(db.Database.GetConnectionString()));

        await SendAsync(caller, request, world, _ => { });
        await SendAsync(caller, request, world, builder => CountCommands(builder, connectionString, commands));

        return commands;
    }

    // Copies of the seeded project, each in a group of its own: one private, one open, and so on.
    private Task SetAccessAsync(int spaceId, int count) => Run<SquidDbContext>(db => db.Database.ExecuteSqlRawAsync($"""
        DELETE FROM project_access; DELETE FROM project WHERE id > 100000; DELETE FROM project_group WHERE id > 100000;
        INSERT INTO project_group SELECT (jsonb_populate_record(g, jsonb_build_object('id', 100000 + n, 'name', 'group ' || n, 'slug', 'group-' || n, 'space_id', {spaceId}))).* FROM project_group g, generate_series(1, {count}) n WHERE g.id < 100000;
        INSERT INTO project SELECT (jsonb_populate_record(p, jsonb_build_object('id', 100000 + n, 'name', 'copy ' || n, 'slug', 'copy-' || n, 'space_id', {spaceId}, 'project_group_id', 100000 + n))).* FROM project p, generate_series(1, {count}) n WHERE p.id < 100000;
        INSERT INTO project_access (project_id, space_id, access) SELECT 100000 + n, {spaceId}, 1 + n % 2 FROM generate_series(1, {count}) n;
        """));

    private async Task SendAsync(Caller caller, Request request, World world, Action<ContainerBuilder> registration)
    {
        void Register(ContainerBuilder builder)
        {
            registration(builder);
            builder.RegisterInstance<ICurrentUser>(new CostCaller(UserIdOf(caller))).SingleInstance();
        }

        try
        {
            await Run<IMediator>(mediator => Send(mediator, request, world), Register);
        }
        catch (Exception)
        {
            // Refusals and handler outcomes are irrelevant here: only the commands issued are counted.
        }
    }

    private static Task Send(IMediator mediator, Request request, World world) => request switch
    {
        Request.ScopedCommand => mediator.SendAsync<DeleteChannelsCommand, DeleteChannelsResponse>(new DeleteChannelsCommand { SpaceId = 1, Ids = [world.Channel1] }),
        Request.PolledRead => mediator.RequestAsync<GetServerTaskLogsRequest, GetServerTaskLogsResponse>(new GetServerTaskLogsRequest { TaskId = world.Task1 }),
        Request.SpaceOnlyCommand => mediator.SendAsync<DeleteExternalFeedsCommand, DeleteExternalFeedsResponse>(new DeleteExternalFeedsCommand { SpaceId = 1, Ids = [world.Feed1] }),
        Request.GroupRead => mediator.RequestAsync<GetProjectGroupRequest, GetProjectGroupResponse>(new GetProjectGroupRequest { SpaceId = 1, Id = world.Group1 }),
        Request.GroupChange => mediator.SendAsync<DeleteProjectGroupsCommand, DeleteProjectGroupsResponse>(new DeleteProjectGroupsCommand { SpaceId = 1, Ids = [world.Group1] }),
        Request.Summaries => mediator.RequestAsync<GetProjectSummariesRequest, GetProjectSummariesResponse>(new GetProjectSummariesRequest { SpaceId = 1 }),
        _ => mediator.RequestAsync<GetProjectsRequest, GetProjectsResponse>(new GetProjectsRequest { SpaceId = 1, PageIndex = 1, PageSize = 20 })
    };

    private static void CountCommands(ContainerBuilder builder, string connectionString, CountingCommands commands)
    {
        var options = new DbContextOptionsBuilder<SquidDbContext>().UseNpgsql(connectionString).UseSnakeCaseNamingConvention().AddInterceptors(commands).Options;

        builder.Register(c => new SquidDbContext(options, new InternalUser(), c.Resolve<IAuditDocumentRegistry>())).AsSelf().As<DbContext>().AsImplementedInterfaces().InstancePerLifetimeScope();
    }

    private sealed class CountingCommands : DbCommandInterceptor
    {
        private static readonly string[] AuthorizationTables = ["team_member", "scoped_user_role", "user_role_permission"];

        public int Authorization { get; private set; }
        public int Resolver { get; private set; }
        public int Visibility { get; private set; }
        public int ProjectAccess { get; private set; }
        public int All { get; private set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            All++;
            Classify(command.CommandText);

            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }

        private void Classify(string sql)
        {
            if (sql.Contains(ResourceScopeQueryTags.Resolver, StringComparison.Ordinal)) Resolver++;
            else if (sql.Contains(ResourceScopeQueryTags.Visibility, StringComparison.Ordinal)) Visibility++;
            else if (sql.Contains(ResourceScopeQueryTags.ProjectAccess, StringComparison.Ordinal)) ProjectAccess++;
            else if (AuthorizationTables.Any(table => sql.Contains(table, StringComparison.Ordinal))) Authorization++;
        }
    }

    private static int UserIdOf(Caller caller) => 7100 + (int)caller;

    private sealed class CostCaller(int id) : ICurrentUser
    {
        public int? Id => id;
        public string Name => $"cost-{id}";
        public bool IsInternal => false;
    }

    private async Task<World> SeedAsync()
    {
        World world = null;

        await Run<IRepository, IUnitOfWork, SquidDbContext>(async (repository, unitOfWork, db) =>
        {
            var builder = new TestDataBuilder(repository, unitOfWork);
            var lifecycle = await builder.CreateLifecycleAsync();
            var group = await builder.CreateProjectGroupAsync();
            var staging = await builder.CreateEnvironmentAsync("Staging");
            var project = await builder.CreateProjectAsync(0, 0, group.Id, lifecycle.Id, "Project One");
            var channel = await db.Set<Channel>().SingleAsync(c => c.ProjectId == project.Id);
            var task = await builder.CreateServerTaskAsync();
            var feed = db.Set<ExternalFeed>().Add(new ExternalFeed { FeedType = "NuGet", FeedUri = "https://feed.invalid/v3/index.json", Name = "Feed", Slug = "feed", SpaceId = 1, LastModifiedDate = DateTimeOffset.UtcNow }).Entity;

            task.ProjectId = project.Id;
            task.EnvironmentId = staging.Id;
            await db.SaveChangesAsync();

            world = new World(project.Id, channel.Id, task.Id, staging.Id, feed.Id, group.Id);
        });

        await GrantAsync(world);

        return world;
    }

    private async Task GrantAsync(World w)
    {
        await Run<ITeamDataProvider, IUserRoleDataProvider, IScopedUserRoleDataProvider>(async (teams, roles, scopedRoles) =>
        {
            var everything = await RoleAsync(roles, "Everything", Enum.GetValues<Permission>().Where(p => p != Permission.AdministerSystem));
            var administrator = await RoleAsync(roles, "Administrator", BuiltInRoles.SystemAdministrator.Permissions);
            var viewer = await RoleAsync(roles, "Viewer", [Permission.ProjectEdit]);

            await GrantAsync(teams, scopedRoles, Caller.SystemAdministrator, administrator, new Scope([], []));
            await GrantAsync(teams, scopedRoles, Caller.Unrestricted, everything, new Scope([], []));
            await GrantAsync(teams, scopedRoles, Caller.WithoutPermission, viewer, new Scope([], []));
            await GrantAsync(teams, scopedRoles, Caller.ProjectScoped, everything, new Scope([w.Project1], []));
            await GrantAsync(teams, scopedRoles, Caller.EnvironmentScoped, everything, new Scope([], [w.Staging]));
            await GrantAsync(teams, scopedRoles, Caller.SpaceUnrestricted, everything, new Scope([], [], SpaceId: 1));
            await GrantAsync(teams, scopedRoles, Caller.InTwoSpaces, everything, new Scope([], [], SpaceId: 1));
            await GrantAsync(teams, scopedRoles, Caller.InTwoSpaces, everything, new Scope([], [], SpaceId: 2));
        });
    }

    private static async Task<int> RoleAsync(IUserRoleDataProvider roles, string name, IEnumerable<Permission> permissions)
    {
        var role = new UserRole { Name = name, IsBuiltIn = false };

        await roles.AddAsync(role);
        await roles.SetPermissionsAsync(role.Id, permissions.Select(p => p.ToString()).ToList());

        return role.Id;
    }

    private sealed record Scope(List<int> Projects, List<int> Environments, int? SpaceId = null);

    private static async Task GrantAsync(ITeamDataProvider teams, IScopedUserRoleDataProvider scopedRoles, Caller caller, int roleId, Scope scope)
    {
        var team = new Team { Name = $"cost-{caller}-{scope.SpaceId}", SpaceId = 1 };
        await teams.AddAsync(team);
        await teams.AddMemberAsync(new TeamMember { TeamId = team.Id, UserId = UserIdOf(caller) });

        var scopedRole = new ScopedUserRole { TeamId = team.Id, UserRoleId = roleId, SpaceId = scope.SpaceId };
        await scopedRoles.AddAsync(scopedRole);

        if (scope.Projects.Count > 0) await scopedRoles.SetProjectScopeAsync(scopedRole.Id, scope.Projects);
        if (scope.Environments.Count > 0) await scopedRoles.SetEnvironmentScopeAsync(scopedRole.Id, scope.Environments);
    }
}
