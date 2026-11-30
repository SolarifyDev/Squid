using System.Net;
using System.Net.Http;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Moq;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Authorization;
using Squid.Core.Services.Authorization.Exceptions;
using Squid.Core.Services.DataSeeding;
using Squid.Core.Services.Http;
using Squid.Core.Services.Identity;
using Squid.Core.Services.Teams;
using Squid.IntegrationTests.Helpers;
using Squid.Message.Commands.Authorization;
using Squid.Message.Commands.Deployments.Account;
using Squid.Message.Commands.Deployments.Certificate;
using Squid.Message.Commands.Deployments.ExternalFeed;
using Squid.Message.Commands.Deployments.LifeCycle;
using Squid.Message.Commands.Deployments.Project;
using Squid.Message.Commands.Deployments.Variable;
using Squid.Message.Commands.Machine;
using Squid.Message.Commands.TargetTag;
using Squid.Message.Commands.Teams;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Project;
using Squid.Message.Requests.Deployments.Account;
using Squid.Message.Requests.Deployments.Certificate;
using Squid.Message.Requests.Deployments.ExternalFeed;
using Squid.Message.Requests.Deployments.LifeCycle;
using Squid.Message.Requests.Deployments.Project;
using Squid.Message.Requests.Machines;
using Squid.Message.Requests.TargetTag;

namespace Squid.IntegrationTests.Services.Authorization;

/// <summary>
/// Resources that belong to a space but sit in no project or environment (lifecycles, accounts, certificates, feeds, machine policies,
/// target tags, teams, role assignments, library variable sets), through the REAL mediator pipeline on REAL Postgres with spaces 1 and 2.
/// The HTTP client factory is replaced by a recording one, so a feed search can be shown to make no upstream call when refused. Callers
/// hold every permission except AdministerSystem through one role: SpaceOne in space 1, SpaceTwo in space 2, BothSpaces in both; plus a
/// system administrator and the internal (job) caller.
/// </summary>
public class SpaceLevelResourceAuthorizationIntegrationTests : TestBase
{
    public enum Caller { SpaceOne, SpaceTwo, BothSpaces, Administrator, Internal }

    public enum Outcome { Authorized, NotFound, Denied }

    private sealed record Space(int Id, int Lifecycle, int Account, int Certificate, int Feed, int Policy, int Tag, int Team, int Assignment, int LibrarySet, int LibraryVariableSet, int Group, int Project, int Environment);

    private sealed record World(Space One, Space Two, int DefaultPolicy, int SharedTeam);

    private readonly RecordingHttpClientFactory _upstream = new();

    public SpaceLevelResourceAuthorizationIntegrationTests() : base("SpaceLevelResourceAuthorization", "squid_it_space_level_resource_authorization")
    {
    }

    // One read and one write per kind, on the resource of space `s`, naming space `named`.
    private static readonly Dictionary<string, Func<IMediator, Space, int, Task>> ById = new()
    {
        ["write lifecycle"] = (m, s, named) => m.SendAsync<DeleteLifeCyclesCommand, DeleteLifeCyclesResponse>(new DeleteLifeCyclesCommand { SpaceId = named, Ids = [s.Lifecycle] }),
        ["write account"] = (m, s, named) => m.SendAsync<DeleteDeploymentAccountsCommand, DeleteDeploymentAccountsResponse>(new DeleteDeploymentAccountsCommand { SpaceId = named, Ids = [s.Account] }),
        ["write certificate"] = (m, s, named) => m.SendAsync<DeleteCertificatesCommand, DeleteCertificatesResponse>(new DeleteCertificatesCommand { SpaceId = named, Ids = [s.Certificate] }),
        ["read feed (search upstream)"] = (m, s, named) => m.RequestAsync<SearchFeedPackagesRequest, SearchFeedPackagesResponse>(new SearchFeedPackagesRequest { SpaceId = named, FeedId = s.Feed, Query = "pkg" }),
        ["read feed (versions upstream)"] = (m, s, named) => m.RequestAsync<SearchFeedPackageVersionsRequest, SearchFeedPackageVersionsResponse>(new SearchFeedPackageVersionsRequest { SpaceId = named, FeedId = s.Feed, PackageId = "pkg" }),
        ["write feed"] = (m, s, named) => m.SendAsync<DeleteExternalFeedsCommand, DeleteExternalFeedsResponse>(new DeleteExternalFeedsCommand { SpaceId = named, Ids = [s.Feed] }),
        ["read machine policy"] = (m, s, named) => m.RequestAsync<GetMachinePolicyRequest, GetMachinePolicyResponse>(new GetMachinePolicyRequest { SpaceId = named, Id = s.Policy }),
        ["write machine policy"] = (m, s, named) => m.SendAsync<DeleteMachinePolicyCommand, DeleteMachinePolicyResponse>(new DeleteMachinePolicyCommand { SpaceId = named, Id = s.Policy }),
        ["write target tag"] = (m, s, named) => m.SendAsync<DeleteTargetTagsCommand, DeleteTargetTagsResponse>(new DeleteTargetTagsCommand { SpaceId = named, Ids = [s.Tag] }),
        ["write team"] = (m, s, named) => m.SendAsync<AddTeamMemberCommand, AddTeamMemberResponse>(new AddTeamMemberCommand { SpaceId = named, TeamId = s.Team, UserId = 7399 }),
        ["write role assignment"] = (m, s, named) => m.SendAsync<RemoveRoleFromTeamCommand, RemoveRoleFromTeamResponse>(new RemoveRoleFromTeamCommand { SpaceId = named, TeamId = s.Team, ScopedUserRoleId = s.Assignment }),
        ["write library variable set"] = (m, s, named) => m.SendAsync<UpdateVariableSetCommand, UpdateVariableSetResponse>(new UpdateVariableSetCommand { SpaceId = named, Id = s.LibrarySet, Name = "renamed", OwnerType = VariableSetOwnerType.LibraryVariableSet, OwnerId = s.LibraryVariableSet })
    };

    private static bool CallsUpstream(string caseName) => caseName.Contains("upstream", StringComparison.Ordinal);

    public static TheoryData<string, int> ByIdInBothNamedSpaces()
    {
        var data = new TheoryData<string, int>();

        foreach (var name in ById.Keys)
        foreach (var named in new[] { 1, 2 })
            data.Add(name, named);

        return data;
    }

    public static TheoryData<string> ByIdCases => new(ById.Keys);

    /// <summary>A caller whose only role is in space 1 is refused a space-2 resource: as not found naming space 1, denied naming space 2; no upstream call is made.</summary>
    [Theory]
    [MemberData(nameof(ByIdInBothNamedSpaces))]
    public async Task SpaceOneCaller_ReachingASpaceTwoResource_IsRefused_WithoutAnUpstreamCall(string caseName, int named)
    {
        var w = await SeedAsync();

        var outcome = await OutcomeAsync(Caller.SpaceOne, m => ById[caseName](m, w.Two, named));

        outcome.ShouldBe(named == 1 ? Outcome.NotFound : Outcome.Denied, customMessage: caseName);
        _upstream.Calls.ShouldBe(0, customMessage: $"{caseName}: a refused message must not reach the feed with the other space's stored credentials");
    }

    [Theory]
    [MemberData(nameof(ByIdInBothNamedSpaces))]
    public async Task CallerWithRolesInBothSpaces_AndAdministrator_ReachTheSpaceTwoResource(string caseName, int named)
    {
        var w = await SeedAsync();

        (await OutcomeAsync(Caller.BothSpaces, m => ById[caseName](m, w.Two, named))).ShouldBe(Outcome.Authorized, customMessage: $"{caseName} as both-spaces");
        (await OutcomeAsync(Caller.Administrator, m => ById[caseName](m, w.Two, named))).ShouldBe(Outcome.Authorized, customMessage: $"{caseName} as administrator");

        if (CallsUpstream(caseName)) _upstream.Calls.ShouldBeGreaterThan(0, customMessage: "the recording client must see the authorized search, or the no-upstream-call assertion proves nothing");
    }

    [Theory]
    [MemberData(nameof(ByIdCases))]
    public async Task SpaceOneCaller_OwnSpaceResource_AndMissingId_ReachTheHandler(string caseName)
    {
        var w = await SeedAsync();
        var missing = new Space(1, 987601, 987602, 987603, 987604, 987605, 987606, 987607, 987608, 987609, 987610, 987611, 987612, 987613);

        (await OutcomeAsync(Caller.SpaceOne, m => ById[caseName](m, w.One, 1))).ShouldBe(Outcome.Authorized, customMessage: $"{caseName}: own space");
        (await OutcomeAsync(Caller.SpaceOne, m => ById[caseName](m, missing, 1))).ShouldBe(Outcome.Authorized, customMessage: $"{caseName}: missing id");
    }

    /// <summary>Resources every space shares stay reachable from every space, as before: the default machine policy and a space-0 team.</summary>
    [Fact]
    public async Task SharedResources_StayReachableFromEverySpace()
    {
        var w = await SeedAsync();

        (await OutcomeAsync(Caller.SpaceTwo, m => m.RequestAsync<GetMachinePolicyRequest, GetMachinePolicyResponse>(new GetMachinePolicyRequest { SpaceId = 2, Id = w.DefaultPolicy }))).ShouldBe(Outcome.Authorized, customMessage: "default policy from space 2");
        (await OutcomeAsync(Caller.SpaceTwo, m => m.SendAsync<AddTeamMemberCommand, AddTeamMemberResponse>(new AddTeamMemberCommand { SpaceId = 2, TeamId = w.SharedTeam, UserId = 7399 }))).ShouldBe(Outcome.Authorized, customMessage: "space-0 team from space 2");
    }

    // A create or update naming space 1 that references a space-only resource of space 2.
    private static readonly Dictionary<string, Func<IMediator, World, Task>> NestedForeign = new()
    {
        ["project of space 1 on a space-2 lifecycle"] = (m, w) => m.SendAsync<CreateProjectCommand, CreateProjectResponse>(new CreateProjectCommand { Project = new CreateOrUpdateProjectModel { SpaceId = 1, Name = "cross", ProjectGroupId = w.One.Group, LifecycleId = w.Two.Lifecycle } }),
        ["project of space 1 including a space-2 library variable set"] = (m, w) => m.SendAsync<CreateProjectCommand, CreateProjectResponse>(new CreateProjectCommand { Project = new CreateOrUpdateProjectModel { SpaceId = 1, Name = "cross", ProjectGroupId = w.One.Group, LifecycleId = w.One.Lifecycle, IncludedLibraryVariableSetIds = [w.Two.LibraryVariableSet] } }),
        ["space-1 team given a space-2 role assignment to remove"] = (m, w) => m.SendAsync<RemoveRoleFromTeamCommand, RemoveRoleFromTeamResponse>(new RemoveRoleFromTeamCommand { SpaceId = 1, TeamId = w.One.Team, ScopedUserRoleId = w.Two.Assignment }),
        ["space-1 policy saved with a space-2 update account"] = (m, w) => m.SendAsync<SaveMachinePolicyCommand, SaveMachinePolicyResponse>(new SaveMachinePolicyCommand { MachinePolicy = new() { Id = w.One.Policy, SpaceId = 1, Name = "p", MachineUpdatePolicy = new() { TentacleUpdateAccountId = w.Two.Account } } })
    };

    public static TheoryData<string, Caller> NestedForeignCases()
    {
        var data = new TheoryData<string, Caller>();

        foreach (var name in NestedForeign.Keys)
        foreach (var caller in new[] { Caller.SpaceOne, Caller.BothSpaces })
            data.Add(name, caller);

        return data;
    }

    [Theory]
    [MemberData(nameof(NestedForeignCases))]
    public async Task NestedSpaceOnlyIdOfAnotherSpace_IsRefused(string caseName, Caller caller)
    {
        var w = await SeedAsync();

        (await OutcomeAsync(caller, m => NestedForeign[caseName](m, w))).ShouldBe(Outcome.NotFound, customMessage: caseName);
    }

    /// <summary>The dashboard asked for space-2 ids from space 1 returns none of their rows (it returned them before).</summary>
    [Fact]
    public async Task ProjectSummaries_AskedForIdsOfAnotherSpace_ReturnNoneOfTheirRows()
    {
        var w = await SeedAsync();

        var summary = await AsAsync(Caller.SpaceOne, m => m.RequestAsync<GetProjectSummariesRequest, GetProjectSummariesResponse>(new GetProjectSummariesRequest { SpaceId = 1, ProjectIds = [w.One.Project, w.Two.Project], ProjectGroupIds = [w.One.Group, w.Two.Group], EnvironmentIds = [w.One.Environment, w.Two.Environment] }));

        summary.Data.Groups.Select(g => g.Id).ShouldBe([w.One.Group]);
        summary.Data.Groups.SelectMany(g => g.Projects).Select(p => p.Id).ShouldNotContain(w.Two.Project);
        summary.Data.Environments.Select(e => e.Id).ShouldBe([w.One.Environment]);
    }

    /// <summary>The policy list of a space shows its own policies and the shared default, no longer another space's policies.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task MachinePolicies_ListTheSpacesOwnAndTheSharedDefault(int spaceId)
    {
        var w = await SeedAsync();
        var own = spaceId == 1 ? w.One : w.Two;
        var other = spaceId == 1 ? w.Two : w.One;

        var list = await AsAsync(spaceId == 1 ? Caller.SpaceOne : Caller.SpaceTwo, m => m.RequestAsync<GetMachinePoliciesRequest, GetMachinePoliciesResponse>(new GetMachinePoliciesRequest { SpaceId = spaceId }));

        list.Data.MachinePolicies.Select(p => p.Id).ShouldBe([w.DefaultPolicy, own.Policy], ignoreOrder: true);
        list.Data.MachinePolicies.Select(p => p.Id).ShouldNotContain(other.Policy);
    }

    /// <summary>
    /// The non-breaking guarantee: the space-1 caller's reads of their own space are identical to the internal caller's, whose path
    /// authorization never touches. Both read from the database (stored timestamps are microsecond precision).
    /// </summary>
    [Fact]
    public async Task SpaceOneCaller_OwnSpaceReads_AreIdenticalToTheUnauthorizedPath()
    {
        var w = await SeedAsync();

        foreach (var (name, read) in OwnSpaceReads(w))
            (await read(Caller.SpaceOne)).ShouldBe(await read(Caller.Internal), customMessage: name);
    }

    private IEnumerable<(string Name, Func<Caller, Task<string>> Read)> OwnSpaceReads(World w)
    {
        yield return ("machine policy", c => JsonOf(c, m => m.RequestAsync<GetMachinePolicyRequest, GetMachinePolicyResponse>(new GetMachinePolicyRequest { SpaceId = 1, Id = w.One.Policy })));
        yield return ("machine policies", c => JsonOf(c, m => m.RequestAsync<GetMachinePoliciesRequest, GetMachinePoliciesResponse>(new GetMachinePoliciesRequest { SpaceId = 1 })));
        yield return ("lifecycles", c => JsonOf(c, m => m.RequestAsync<GetLifecycleRequest, GetLifeCycleResponse>(new GetLifecycleRequest { SpaceId = 1, PageIndex = 1, PageSize = 50 })));
        yield return ("accounts", c => JsonOf(c, m => m.RequestAsync<GetDeploymentAccountsRequest, GetDeploymentAccountsResponse>(new GetDeploymentAccountsRequest { SpaceId = 1, PageIndex = 1, PageSize = 50 })));
        yield return ("certificates", c => JsonOf(c, m => m.RequestAsync<GetCertificatesRequest, GetCertificatesResponse>(new GetCertificatesRequest { SpaceId = 1, PageIndex = 1, PageSize = 50 })));
        yield return ("feeds", c => JsonOf(c, m => m.RequestAsync<GetExternalFeedsRequest, GetExternalFeedsResponse>(new GetExternalFeedsRequest { SpaceId = 1, PageIndex = 1, PageSize = 50 })));
        yield return ("target tags", c => JsonOf(c, m => m.RequestAsync<GetTargetTagsRequest, GetTargetTagsResponse>(new GetTargetTagsRequest { SpaceId = 1 })));
        yield return ("summaries by id", c => JsonOf(c, m => m.RequestAsync<GetProjectSummariesRequest, GetProjectSummariesResponse>(new GetProjectSummariesRequest { SpaceId = 1, ProjectIds = [w.One.Project] })));
    }

    // ── Drivers ──────────────────────────────────────────────────────────────────────────────────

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
        catch (Exception ex) when (!RaisedByAuthorization(ex))
        {
            // Authorized: the handler ran and failed on its own terms (not found, invalid state, an unreachable feed, ...).
            return Outcome.Authorized;
        }
    }

    private static bool RaisedByAuthorization(Exception ex) => ThrowSite(ex).Contains("Squid.Core.Services.Authorization", StringComparison.Ordinal) || ThrowSite(ex).Contains("Squid.Core.Middlewares.Authorization", StringComparison.Ordinal);

    private static string ThrowSite(Exception ex) => ex.StackTrace?.Split('\n').FirstOrDefault(line => line.TrimStart().StartsWith("at Squid.", StringComparison.Ordinal)) ?? string.Empty;

    private async Task<T> AsAsync<T>(Caller caller, Func<IMediator, Task<T>> send) => await Run<IMediator, T>(send, AsCaller(caller));

    private async Task<string> JsonOf<T>(Caller caller, Func<IMediator, Task<T>> send) => JsonSerializer.Serialize(await AsAsync(caller, send));

    private Action<ContainerBuilder> AsCaller(Caller caller) => builder =>
    {
        builder.RegisterInstance<ICurrentUser>(caller == Caller.Internal ? new InternalUser() : new SpaceCaller(UserIdOf(caller))).SingleInstance();
        builder.RegisterInstance(_upstream.Factory).As<ISquidHttpClientFactory>().SingleInstance();
    };

    private static int UserIdOf(Caller caller) => 7300 + (int)caller;

    private sealed class SpaceCaller(int id) : ICurrentUser
    {
        public int? Id => id;
        public string Name => $"space-level-caller-{id}";
        public bool IsInternal => false;
    }

    /// <summary>Counts every HTTP client handed out and answers every request with 404, so no real feed is ever contacted.</summary>
    private sealed class RecordingHttpClientFactory
    {
        private int _calls;

        public RecordingHttpClientFactory()
        {
            var factory = new Mock<ISquidHttpClientFactory>();

            factory.Setup(f => f.CreateClient(It.IsAny<TimeSpan?>(), It.IsAny<bool>(), It.IsAny<Dictionary<string, string>>())).Returns(() => Record());

            Factory = factory.Object;
        }

        public ISquidHttpClientFactory Factory { get; }

        public int Calls => _calls;

        private HttpClient Record()
        {
            Interlocked.Increment(ref _calls);

            return new HttpClient(new NotFoundHandler());
        }

        private sealed class NotFoundHandler : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    // ── World ────────────────────────────────────────────────────────────────────────────────────

    private async Task<World> SeedAsync()
    {
        var one = await SeedSpaceAsync(1);
        var two = await SeedSpaceAsync(2);
        var (defaultPolicy, sharedTeam) = await SeedSharedAsync();

        await GrantCallersAsync();

        return new World(one, two, defaultPolicy, sharedTeam);
    }

    private async Task<Space> SeedSpaceAsync(int spaceId)
    {
        Space space = null;

        await Run<IRepository, IUnitOfWork, SquidDbContext>(async (repository, unitOfWork, db) =>
        {
            var builder = new TestDataBuilder(repository, unitOfWork);
            var now = Microseconds(DateTimeOffset.UtcNow);
            var lifecycle = await builder.CreateLifecycleAsync($"Lifecycle {spaceId}");
            var group = await builder.CreateProjectGroupAsync($"Group {spaceId}");
            var environment = await builder.CreateEnvironmentAsync($"Environment {spaceId}");
            var project = await builder.CreateProjectAsync(0, 0, group.Id, lifecycle.Id, $"Project {spaceId}");
            var account = await AddAsync(db, new DeploymentAccount { Name = $"Account {spaceId}", Slug = $"account-{spaceId}", AccountType = AccountType.UsernamePassword, SpaceId = spaceId, CreatedDate = now, LastModifiedDate = now });
            var certificate = await AddAsync(db, new Certificate { Name = $"Certificate {spaceId}", CertificateData = "data", Thumbprint = $"thumb-{spaceId}", NotAfter = now.AddYears(1), NotBefore = now, SpaceId = spaceId, CreatedDate = now, LastModifiedDate = now });
            var feed = await AddAsync(db, new ExternalFeed { FeedType = "NuGet", FeedUri = "https://feed.invalid/v3/index.json", Username = "user", Password = $"secret-of-space-{spaceId}", Name = $"Feed {spaceId}", Slug = $"feed-{spaceId}", SpaceId = spaceId, CreatedDate = now, LastModifiedDate = now });
            var policy = await AddAsync(db, new MachinePolicy { Name = $"Policy {spaceId}", SpaceId = spaceId, CreatedDate = now, LastModifiedDate = now });
            var tag = await AddAsync(db, new TargetTag { Name = $"tag-{spaceId}", SpaceId = spaceId });
            var team = await AddAsync(db, new Team { Name = $"Team {spaceId}", SpaceId = spaceId });
            var assignedRole = await AddAsync(db, new UserRole { Name = $"Assigned role {spaceId}", IsBuiltIn = false });
            var assignment = await AddAsync(db, new ScopedUserRole { TeamId = team.Id, UserRoleId = assignedRole.Id, SpaceId = spaceId });
            var librarySet = await builder.CreateVariableSetAsync(VariableSetOwnerType.LibraryVariableSet, 0);
            var libraryVariableSet = await AddAsync(db, new LibraryVariableSet { Name = $"Library {spaceId}", VariableSetId = librarySet.Id, ContentType = "Variables", Json = string.Empty, SpaceId = spaceId, CreatedDate = now, LastModifiedDate = now });

            librarySet.OwnerId = libraryVariableSet.Id;

            foreach (var row in new object[] { lifecycle, group, environment, project, librarySet }) db.Entry(row).Property("SpaceId").CurrentValue = spaceId;
            foreach (var channel in db.Set<Channel>().Where(c => c.ProjectId == project.Id)) channel.SpaceId = spaceId;

            await db.SaveChangesAsync();

            space = new Space(spaceId, lifecycle.Id, account.Id, certificate.Id, feed.Id, policy.Id, tag.Id, team.Id, assignment.Id, librarySet.Id, libraryVariableSet.Id, group.Id, project.Id, environment.Id);
        });

        return space;
    }

    private async Task<(int DefaultPolicy, int SharedTeam)> SeedSharedAsync()
    {
        (int, int) shared = default;

        await Run<SquidDbContext>(async db =>
        {
            var now = Microseconds(DateTimeOffset.UtcNow);
            var policy = await AddAsync(db, new MachinePolicy { Name = "Default Machine Policy", SpaceId = 1, IsDefault = true, CreatedDate = now, LastModifiedDate = now });
            var team = await AddAsync(db, new Team { Name = "Shared team", SpaceId = 0 });

            shared = (policy.Id, team.Id);
        });

        return shared;
    }

    private async Task GrantCallersAsync()
    {
        await Run<ITeamDataProvider, IUserRoleDataProvider, IScopedUserRoleDataProvider>(async (teams, roles, scopedRoles) =>
        {
            var everything = await RoleAsync(roles, "Everything but system administration", Enum.GetValues<Permission>().Where(p => p != Permission.AdministerSystem));
            var administrator = await RoleAsync(roles, "Administrator", BuiltInRoles.SystemAdministrator.Permissions);

            await GrantAsync(teams, scopedRoles, Caller.SpaceOne, everything, [1]);
            await GrantAsync(teams, scopedRoles, Caller.SpaceTwo, everything, [2]);
            await GrantAsync(teams, scopedRoles, Caller.BothSpaces, everything, [1, 2]);
            await GrantAsync(teams, scopedRoles, Caller.Administrator, administrator, [null]);
        });
    }

    private static async Task<int> RoleAsync(IUserRoleDataProvider roles, string name, IEnumerable<Permission> permissions)
    {
        var role = new UserRole { Name = name, IsBuiltIn = false };

        await roles.AddAsync(role);
        await roles.SetPermissionsAsync(role.Id, permissions.Select(p => p.ToString()).ToList());

        return role.Id;
    }

    private static async Task GrantAsync(ITeamDataProvider teams, IScopedUserRoleDataProvider scopedRoles, Caller caller, int roleId, int?[] spaces)
    {
        var team = new Team { Name = $"team-{caller}", SpaceId = 1 };
        await teams.AddAsync(team);
        await teams.AddMemberAsync(new TeamMember { TeamId = team.Id, UserId = UserIdOf(caller) });

        foreach (var spaceId in spaces) await scopedRoles.AddAsync(new ScopedUserRole { TeamId = team.Id, UserRoleId = roleId, SpaceId = spaceId });
    }

    private static DateTimeOffset Microseconds(DateTimeOffset value) => new(value.Ticks - value.Ticks % 10, value.Offset);

    private static async Task<T> AddAsync<T>(SquidDbContext db, T entity) where T : class
    {
        db.Set<T>().Add(entity);
        await db.SaveChangesAsync();

        return entity;
    }
}
