using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Authorization;
using Squid.Core.Services.Authorization.Exceptions;
using Squid.Core.Services.Authorization.Scopes;
using Squid.Core.Services.DataSeeding;
using Squid.Core.Services.Events;
using Squid.Core.Services.Identity;
using Squid.Message.Commands.Authorization;
using Squid.Message.Commands.Teams;
using Squid.Message.Enums;
using Squid.Message.Models.Authorization;

namespace Squid.IntegrationTests.Services.Authorization;

/// <summary>
/// A space's owners team (a team of no space that is the space's <c>OwnerTeamId</c>) belongs to the space it owns, through the REAL resolvers
/// and mediator pipeline on REAL Postgres. World: spaces A, B and D. Owners A and Owners B are the auto-created owners teams of A and B (Space
/// Owner in their space); the administrators team holds System Administrator without a space and is D's owners team, as a seeded install
/// makes it of the default space; Team D is an ordinary team of space D. Each owner is a member of their owners team; the owner of D holds
/// Space Owner through Team D.
/// </summary>
public class OwnersTeamAuthorizationIntegrationTests : IntegrationTestBase<OwnersTeamAuthorizationIntegrationTests>
{
    public enum Caller { OwnerOfA, OwnerOfD, Administrator }

    public enum Target { OwnersA, OwnersB, Administrators }

    public enum Outcome { Authorized, NotFound, Denied }

    private sealed record SeededTeam(int Id, int Assignment);

    private sealed record World(int A, int B, int D, SeededTeam OwnersA, SeededTeam OwnersB, SeededTeam Administrators, SeededTeam TeamD, int ViewerRole);

    public OwnersTeamAuthorizationIntegrationTests() : base("OwnersTeamAuthorization", "squid_it_owners_team_authorization")
    {
    }

    [Fact]
    public async Task Resolvers_PlaceEveryTeamAndAssignment_InOneQueryEach()
    {
        var w = await SeedAsync();
        var teams = new[] { w.OwnersA, w.OwnersB, w.Administrators, w.TeamD };

        var (located, teamQueries) = await LocateAsync(ResourceKind.Team, teams.Select(t => t.Id).Append(987654).ToList());
        var (assignments, assignmentQueries) = await LocateAsync(ResourceKind.ScopedUserRole, teams.Select(t => t.Assignment).ToList());

        teamQueries.ShouldBe(1);
        assignmentQueries.ShouldBe(1);
        located.Select(r => (r.Id, r.SpaceId, r.SpaceIsFixed)).ShouldBe([(w.OwnersA.Id, w.A, false), (w.OwnersB.Id, w.B, false), (w.Administrators.Id, null, false), (w.TeamD.Id, w.D, true)], ignoreOrder: true);
        assignments.Select(r => (r.Id, r.SpaceId, r.SpaceIsFixed)).ShouldBe([(w.OwnersA.Assignment, w.A, false), (w.OwnersB.Assignment, w.B, false), (w.Administrators.Assignment, null, false), (w.TeamD.Assignment, w.D, true)], ignoreOrder: true);
    }

    /// <summary>
    /// The owner of A manages A's owners team as before; B's owners team is answered as if it did not exist; the administrators team (D's
    /// owners team, holding a system-level role) stays a system team the owner of D cannot change; an administrator changes all of them.
    /// </summary>
    [Theory]
    [InlineData(Caller.OwnerOfA, Target.OwnersA, Outcome.Authorized)]
    [InlineData(Caller.OwnerOfA, Target.OwnersB, Outcome.NotFound)]
    [InlineData(Caller.OwnerOfD, Target.Administrators, Outcome.Denied)]
    [InlineData(Caller.Administrator, Target.OwnersA, Outcome.Authorized)]
    [InlineData(Caller.Administrator, Target.OwnersB, Outcome.Authorized)]
    [InlineData(Caller.Administrator, Target.Administrators, Outcome.Authorized)]
    public async Task OwnersTeam_IsChangedByTheOwnersOfTheSpaceItOwns(Caller caller, Target target, Outcome expected)
    {
        var w = await SeedAsync();
        var team = TeamOf(w, target);
        var named = SpaceOf(w, caller);

        (await OutcomeAsync(caller, m => m.SendAsync<AddTeamMemberCommand, AddTeamMemberResponse>(new AddTeamMemberCommand { SpaceId = named, TeamId = team.Id, UserId = 7599 }))).ShouldBe(expected, customMessage: "add a member");
        (await OutcomeAsync(caller, m => m.SendAsync<AssignRoleToTeamCommand, AssignRoleToTeamResponse>(new AssignRoleToTeamCommand { SpaceId = named, TeamId = team.Id, UserRoleId = w.ViewerRole }))).ShouldBe(expected, customMessage: "assign a role");
        (await OutcomeAsync(caller, m => m.SendAsync<UpdateRoleScopeCommand, UpdateRoleScopeResponse>(new UpdateRoleScopeCommand { SpaceId = named, TeamId = team.Id, ScopedUserRoleId = team.Assignment }))).ShouldBe(expected, customMessage: "scope its assignment");
        (await OutcomeAsync(caller, m => m.SendAsync<RemoveTeamMemberCommand, RemoveTeamMemberResponse>(new RemoveTeamMemberCommand { SpaceId = named, TeamId = team.Id, UserId = 7599 }))).ShouldBe(expected, customMessage: "remove a member");
    }

    /// <summary>An owners team given a system-level role becomes a system team at once, however often it was used before (nothing cached).</summary>
    [Fact]
    public async Task OwnersTeam_GivenASystemLevelRole_IsRefusedToItsSpaceOwners_Immediately()
    {
        var w = await SeedAsync();
        Func<IMediator, Task> AddMember(int userId) => m => m.SendAsync<AddTeamMemberCommand, AddTeamMemberResponse>(new AddTeamMemberCommand { SpaceId = w.A, TeamId = w.OwnersA.Id, UserId = userId });

        (await OutcomeAsync(Caller.OwnerOfA, AddMember(7597))).ShouldBe(Outcome.Authorized);
        (await OutcomeAsync(Caller.OwnerOfA, AddMember(7598))).ShouldBe(Outcome.Authorized);

        await Run<SquidDbContext>(db => AddAsync(db, new ScopedUserRole { TeamId = w.OwnersA.Id, UserRoleId = w.ViewerRole, SpaceId = null }));

        (await OutcomeAsync(Caller.OwnerOfA, AddMember(7599))).ShouldBe(Outcome.Denied);
        (await Run<IResourceSpaceCache, bool>(cache => Task.FromResult(cache.TryGet(ResourceKind.Team, w.OwnersA.Id, out _)))).ShouldBeFalse();
    }

    /// <summary>An owners team is held to the space it owns: its owner may not give it a role without a space; an administrator may.</summary>
    [Theory]
    [InlineData(Caller.OwnerOfA, true)]
    [InlineData(Caller.Administrator, false)]
    public async Task OwnersTeam_SystemLevelAssignment_IsRefusedToItsSpaceOwner(Caller caller, bool refused)
    {
        var w = await SeedAsync();
        Task Assign(IMediator m) => m.SendAsync<AssignRoleToTeamCommand, AssignRoleToTeamResponse>(new AssignRoleToTeamCommand { SpaceId = null, TeamId = w.OwnersA.Id, UserRoleId = w.ViewerRole });

        if (refused) await Should.ThrowAsync<SystemRoleAssignmentToSpaceTeamException>(() => Run<IMediator>(Assign, AsCaller(caller)));
        else await Run<IMediator>(Assign, AsCaller(caller));

        (await Run<SquidDbContext, bool>(db => db.Set<ScopedUserRole>().AnyAsync(r => r.TeamId == w.OwnersA.Id && r.SpaceId == null))).ShouldBe(!refused);
    }

    // ── Drivers ──────────────────────────────────────────────────────────────────────────────────

    private async Task<(IReadOnlyList<LocatedResource> Located, int Queries)> LocateAsync(ResourceKind kind, List<int> ids)
    {
        var commands = new CountingCommands();
        var connectionString = await Run<SquidDbContext, string>(db => Task.FromResult(db.Database.GetConnectionString()));
        var options = new DbContextOptionsBuilder<SquidDbContext>().UseNpgsql(connectionString).UseSnakeCaseNamingConvention().AddInterceptors(commands).Options;

        void Count(ContainerBuilder builder) => builder.Register(c => new SquidDbContext(options, new InternalUser(), c.Resolve<IAuditDocumentRegistry>())).AsSelf().As<DbContext>().AsImplementedInterfaces().InstancePerLifetimeScope();

        var located = await Run<IResourceScopeResolverRegistry, IReadOnlyList<LocatedResource>>(registry => registry.Get(kind).LocateAsync(ids, CancellationToken.None), Count);

        return (located, commands.Count);
    }

    private async Task<Outcome> OutcomeAsync(Caller caller, Func<IMediator, Task> send)
    {
        try
        {
            await Run<IMediator>(send, AsCaller(caller));
            return Outcome.Authorized;
        }
        catch (PermissionDeniedException)
        {
            return Outcome.Denied;
        }
        catch (ResourceNotFoundException)
        {
            return Outcome.NotFound;
        }
    }

    private static Action<ContainerBuilder> AsCaller(Caller caller) => builder => builder.RegisterInstance<ICurrentUser>(new OwnersCaller(UserIdOf(caller))).SingleInstance();

    private static SeededTeam TeamOf(World w, Target target) => target switch
    {
        Target.OwnersA => w.OwnersA,
        Target.OwnersB => w.OwnersB,
        _ => w.Administrators
    };

    private static int SpaceOf(World w, Caller caller) => caller == Caller.OwnerOfD ? w.D : w.A;

    private static int UserIdOf(Caller caller) => 7500 + (int)caller;

    private sealed class OwnersCaller(int id) : ICurrentUser
    {
        public int? Id => id;
        public string Name => $"owners-caller-{id}";
        public bool IsInternal => false;
    }

    private sealed class CountingCommands : DbCommandInterceptor
    {
        public int Count { get; private set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Count++;

            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    // ── World ────────────────────────────────────────────────────────────────────────────────────

    private async Task<World> SeedAsync()
    {
        World world = null;

        await Run<IResourceSpaceCache>(cache => { cache.Clear(); return Task.CompletedTask; });

        await Run<SquidDbContext>(async db =>
        {
            var spaceOwner = await RoleAsync(db, "Space Owner", BuiltInRoles.SpaceOwner.Permissions);
            var administrator = await RoleAsync(db, "System Administrator", BuiltInRoles.SystemAdministrator.Permissions);
            var viewer = await RoleAsync(db, "Task Viewer", [Permission.TaskView]);
            var (a, b, d) = (await SpaceAsync(db, "a"), await SpaceAsync(db, "b"), await SpaceAsync(db, "d"));

            var ownersA = await OwnersTeamAsync(db, a, spaceOwner, a.Id, Caller.OwnerOfA);
            var ownersB = await OwnersTeamAsync(db, b, spaceOwner, b.Id, null);
            var administrators = await OwnersTeamAsync(db, d, administrator, null, Caller.Administrator);
            var teamD = await TeamAsync(db, d.Id, spaceOwner, d.Id, Caller.OwnerOfD);

            await AddAsync(db, new ScopedUserRole { TeamId = administrators.Id, UserRoleId = spaceOwner, SpaceId = d.Id });

            world = new World(a.Id, b.Id, d.Id, ownersA, ownersB, administrators, teamD, viewer);
        });

        return world;
    }

    private static async Task<SeededTeam> OwnersTeamAsync(SquidDbContext db, Space space, int roleId, int? grantSpaceId, Caller? member)
    {
        var team = await TeamAsync(db, 0, roleId, grantSpaceId, member);

        space.OwnerTeamId = team.Id;
        await db.SaveChangesAsync();

        return team;
    }

    private static async Task<SeededTeam> TeamAsync(SquidDbContext db, int spaceId, int roleId, int? grantSpaceId, Caller? member)
    {
        var team = await AddAsync(db, new Team { Name = $"team-{Guid.NewGuid():N}", SpaceId = spaceId, IsBuiltIn = spaceId == 0 });
        var assignment = await AddAsync(db, new ScopedUserRole { TeamId = team.Id, UserRoleId = roleId, SpaceId = grantSpaceId });

        if (member != null) await AddAsync(db, new TeamMember { TeamId = team.Id, UserId = UserIdOf(member.Value) });

        return new SeededTeam(team.Id, assignment.Id);
    }

    private static Task<Space> SpaceAsync(SquidDbContext db, string name) => AddAsync(db, new Space { Name = $"space-{name}", Slug = $"space-{name}", Json = "{}", Description = string.Empty });

    private static async Task<int> RoleAsync(SquidDbContext db, string name, IEnumerable<Permission> permissions)
    {
        var role = await AddAsync(db, new UserRole { Name = $"{name}-{Guid.NewGuid():N}", IsBuiltIn = false });

        foreach (var permission in permissions) await AddAsync(db, new UserRolePermission { UserRoleId = role.Id, Permission = permission.ToString() });

        return role.Id;
    }

    private static async Task<T> AddAsync<T>(SquidDbContext db, T entity) where T : class
    {
        db.Set<T>().Add(entity);
        await db.SaveChangesAsync();

        return entity;
    }
}
