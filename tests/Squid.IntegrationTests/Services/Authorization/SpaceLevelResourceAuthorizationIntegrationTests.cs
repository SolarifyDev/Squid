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
using Squid.Core.Services.Machines.Exceptions;
using Squid.Core.Services.Spaces.Exceptions;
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
using Squid.Message.Requests.Teams;

namespace Squid.IntegrationTests.Services.Authorization;

/// <summary>
/// Resources that belong to a space but sit in no project or environment (lifecycles, accounts, certificates, feeds, machine policies,
/// target tags, teams, role assignments, library variable sets), through the REAL mediator pipeline on REAL Postgres with spaces 1 and 2.
/// The HTTP client factory is replaced by a recording one, so a feed search can be shown to make no upstream call when refused. Callers
/// hold every permission except AdministerSystem through one role: SpaceOne in space 1, SpaceTwo in space 2, BothSpaces in both; plus a
/// system administrator, a caller holding the same role at system level, and the internal (job) caller.
/// </summary>
public class SpaceLevelResourceAuthorizationIntegrationTests : IntegrationTestBase<SpaceLevelResourceAuthorizationIntegrationTests>
{
    public enum Caller { SpaceOne, SpaceTwo, BothSpaces, Administrator, Internal, SystemLevel }

    public enum Outcome { Authorized, NotFound, Denied }

    private sealed record Space(int Id, int Lifecycle, int Account, int Certificate, int Feed, int Policy, int Tag, int Team, int Assignment, int LibrarySet, int LibraryVariableSet, int Group, int Project, int Environment, int Machine = 0);

    private sealed record World(Space One, Space Two, int DefaultPolicy, int SharedTeam, int SharedAssignment, int SharedAssignmentRole);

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

    /// <summary>
    /// A team every space shares (space 0) is a system team: changing it, or one of its role assignments (also through the legacy route that
    /// names the caller's own team), needs the permission at system level, so a caller holding it only in spaces is refused whichever space
    /// the message names; a caller holding it at system level, an administrator and the internal caller change it as before. Reading its
    /// members is evaluated as before.
    /// </summary>
    [Theory]
    [InlineData(Caller.SpaceOne, 1, Outcome.Denied)]
    [InlineData(Caller.SpaceTwo, 2, Outcome.Denied)]
    [InlineData(Caller.BothSpaces, 1, Outcome.Denied)]
    [InlineData(Caller.SystemLevel, 1, Outcome.Authorized)]
    [InlineData(Caller.Administrator, 1, Outcome.Authorized)]
    [InlineData(Caller.Internal, 1, Outcome.Authorized)]
    public async Task SharedTeam_IsChangedOnlyAtSystemLevel(Caller caller, int named, Outcome expected)
    {
        var w = await SeedAsync();

        (await OutcomeAsync(caller, m => m.SendAsync<AddTeamMemberCommand, AddTeamMemberResponse>(new AddTeamMemberCommand { SpaceId = named, TeamId = w.SharedTeam, UserId = UserIdOf(caller) }))).ShouldBe(expected, customMessage: "add a member");
        (await OutcomeAsync(caller, m => m.SendAsync<AssignRoleToTeamCommand, AssignRoleToTeamResponse>(new AssignRoleToTeamCommand { SpaceId = named, TeamId = w.SharedTeam, UserRoleId = w.SharedAssignmentRole }))).ShouldBe(expected, customMessage: "assign a role");
        (await OutcomeAsync(caller, m => m.SendAsync<RemoveRoleFromTeamCommand, RemoveRoleFromTeamResponse>(new RemoveRoleFromTeamCommand { SpaceId = named, TeamId = w.One.Team, ScopedUserRoleId = w.SharedAssignment }))).ShouldBe(expected, customMessage: "remove its assignment through a space-1 team");
    }

    [Theory]
    [InlineData(Caller.SpaceOne, Outcome.Denied)]
    [InlineData(Caller.SystemLevel, Outcome.Authorized)]
    [InlineData(Caller.Administrator, Outcome.Authorized)]
    public async Task SharedTeam_MembersAreRead_AsBefore(Caller caller, Outcome expected)
    {
        var w = await SeedAsync();

        (await OutcomeAsync(caller, m => m.RequestAsync<ListTeamMembersRequest, ListTeamMembersResponse>(new ListTeamMembersRequest { TeamId = w.SharedTeam }))).ShouldBe(expected);
    }

    /// <summary>
    /// A team may hold a role in another space than its own (the team settings page offers every space). Such an assignment belongs to its
    /// team, so it is managed where the team is: naming the team's space, or the space the role grants in by a caller holding both.
    /// </summary>
    [Theory]
    [InlineData(Caller.SpaceOne, 1)]
    [InlineData(Caller.BothSpaces, 2)]
    public async Task RoleAssignmentGrantingInAnotherSpace_IsManagedWithItsTeam(Caller caller, int named)
    {
        var w = await SeedAsync();
        var crossSpaceAssignment = await AssignAsync(w.One.Team, 2);

        (await OutcomeAsync(caller, m => m.SendAsync<UpdateRoleScopeCommand, UpdateRoleScopeResponse>(new UpdateRoleScopeCommand { SpaceId = named, TeamId = w.One.Team, ScopedUserRoleId = crossSpaceAssignment }))).ShouldBe(Outcome.Authorized, customMessage: "scope the assignment");
        (await OutcomeAsync(caller, m => m.SendAsync<RemoveRoleFromTeamCommand, RemoveRoleFromTeamResponse>(new RemoveRoleFromTeamCommand { SpaceId = named, TeamId = w.One.Team, ScopedUserRoleId = crossSpaceAssignment }))).ShouldBe(Outcome.Authorized, customMessage: "remove the assignment");
    }

    private async Task<int> AssignAsync(int teamId, int grantSpaceId)
    {
        var id = 0;

        await Run<SquidDbContext>(async db =>
        {
            var role = await AddAsync(db, new UserRole { Name = $"cross-space-{Guid.NewGuid():N}", IsBuiltIn = false });

            id = (await AddAsync(db, new ScopedUserRole { TeamId = teamId, UserRoleId = role.Id, SpaceId = grantSpaceId })).Id;
        });

        return id;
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

    /// <summary>A space lists only its own machine policies, on the legacy list and the canonical page: the default policy seeded in space 1 is space 1's.</summary>
    [Theory]
    [InlineData(Caller.SpaceOne, 1)]
    [InlineData(Caller.SpaceTwo, 2)]
    [InlineData(Caller.BothSpaces, 2)]
    [InlineData(Caller.Administrator, 2)]
    public async Task MachinePolicies_AreListedOnlyInTheirOwnSpace(Caller caller, int spaceId)
    {
        var w = await SeedAsync();
        int[] expected = spaceId == 1 ? [w.One.Policy, w.DefaultPolicy] : [w.Two.Policy];

        var legacy = await AsAsync(caller, m => m.RequestAsync<GetMachinePoliciesRequest, GetMachinePoliciesResponse>(new GetMachinePoliciesRequest { SpaceId = spaceId }));
        var canonical = await AsAsync(caller, m => m.RequestAsync<ListMachinePoliciesRequest, ListMachinePoliciesResponse>(new ListMachinePoliciesRequest { SpaceId = spaceId, Take = 500 }));

        legacy.Data.MachinePolicies.Select(p => p.Id).ShouldBe(expected, ignoreOrder: true);
        canonical.Data.Items.Select(p => p.Id).ShouldBe(expected, ignoreOrder: true);
        canonical.Data.TotalCount.ShouldBe(expected.Length);
    }

    /// <summary>A caller allowed in both spaces (or a system administrator) reaches another space's policy only by naming its space: naming another, a read, save, update or delete finds no such policy.</summary>
    [Theory]
    [InlineData(Caller.BothSpaces)]
    [InlineData(Caller.Administrator)]
    public async Task PolicyOfAnotherSpace_ReadsAsMissing_EvenForACallerAllowedThere(Caller caller)
    {
        var w = await SeedAsync();

        await Should.ThrowAsync<MachinePolicyNotFoundException>(() => AsAsync(caller, m => m.RequestAsync<GetMachinePolicyRequest, GetMachinePolicyResponse>(new GetMachinePolicyRequest { SpaceId = 2, Id = w.One.Policy })));
        await Should.ThrowAsync<MachinePolicyNotFoundException>(() => AsAsync(caller, m => m.SendAsync<SaveMachinePolicyCommand, SaveMachinePolicyResponse>(new SaveMachinePolicyCommand { MachinePolicy = new() { Id = w.One.Policy, SpaceId = 2, Name = "hijacked" } })));
        await Should.ThrowAsync<MachinePolicyNotFoundException>(() => AsAsync(caller, m => m.SendAsync<UpdateMachinePolicyCommand, UpdateMachinePolicyResponse>(new UpdateMachinePolicyCommand { Id = w.One.Policy, MachinePolicy = new() { SpaceId = 2, Name = "hijacked" } })));
        await Should.ThrowAsync<MachinePolicyNotFoundException>(() => AsAsync(caller, m => m.SendAsync<DeleteMachinePolicyCommand, DeleteMachinePolicyResponse>(new DeleteMachinePolicyCommand { SpaceId = 2, Id = w.One.Policy })));

        (await AsAsync(caller, m => m.RequestAsync<GetMachinePolicyRequest, GetMachinePolicyResponse>(new GetMachinePolicyRequest { SpaceId = 1, Id = w.One.Policy }))).Data.Id.ShouldBe(w.One.Policy);
    }

    /// <summary>
    /// A machine may use only a policy of its own space, whoever asks: a space-1 policy is refused on a space-2 machine (edit and registration)
    /// and nothing is written; the machine's own space's policy is accepted; a registration naming an id that matches nothing stores it as before.
    /// </summary>
    [Theory]
    [InlineData(Caller.SpaceTwo)]
    [InlineData(Caller.BothSpaces)]
    [InlineData(Caller.Administrator)]
    public async Task MachineOfSpaceTwo_MayUseOnlyAPolicyOfSpaceTwo(Caller caller)
    {
        var w = await SeedAsync();

        await Should.ThrowAsync<ReferencesOutsideSpaceException>(() => AsAsync(caller, m => m.SendAsync<UpdateMachineCommand, UpdateMachineResponse>(new UpdateMachineCommand { SpaceId = 2, MachineId = w.Two.Machine, MachinePolicyId = w.One.Policy })));
        await Should.ThrowAsync<ReferencesOutsideSpaceException>(() => AsAsync(caller, m => m.SendAsync<RegisterSshCommand, RegisterMachineResponse>(new RegisterSshCommand { SpaceId = 2, MachineName = $"ssh-{caller}-refused", Host = "10.0.0.1", MachinePolicyId = w.One.Policy })));

        (await StoredPolicyOfAsync(w.Two.Machine)).ShouldBeNull("a refused edit writes nothing");
        (await MachineIdNamedAsync($"ssh-{caller}-refused")).ShouldBeNull("a refused registration writes nothing");

        await AsAsync(caller, m => m.SendAsync<UpdateMachineCommand, UpdateMachineResponse>(new UpdateMachineCommand { SpaceId = 2, MachineId = w.Two.Machine, MachinePolicyId = w.Two.Policy }));
        await AsAsync(caller, m => m.SendAsync<RegisterSshCommand, RegisterMachineResponse>(new RegisterSshCommand { SpaceId = 2, MachineName = $"ssh-{caller}-unknown", Host = "10.0.0.1", MachinePolicyId = 987654 }));

        (await StoredPolicyOfAsync(w.Two.Machine)).ShouldBe(w.Two.Policy);
        (await StoredPolicyOfAsync((await MachineIdNamedAsync($"ssh-{caller}-unknown")).Value)).ShouldBe(987654);
    }

    /// <summary>A machine stored with another space's policy (possible before policies belonged to a space) keeps reading and saving while it keeps that policy.</summary>
    [Fact]
    public async Task MachineAlreadyHoldingAPolicyOfAnotherSpace_KeepsSaving()
    {
        var w = await SeedAsync();

        await Run<SquidDbContext>(async db => await db.Set<Machine>().Where(x => x.Id == w.Two.Machine).ExecuteUpdateAsync(x => x.SetProperty(m => m.MachinePolicyId, w.One.Policy)));

        await AsAsync(Caller.SpaceTwo, m => m.SendAsync<UpdateMachineCommand, UpdateMachineResponse>(new UpdateMachineCommand { SpaceId = 2, MachineId = w.Two.Machine, Name = "renamed", MachinePolicyId = w.One.Policy }));

        (await StoredPolicyOfAsync(w.Two.Machine)).ShouldBe(w.One.Policy);
    }

    private async Task<int?> StoredPolicyOfAsync(int machineId) => await Run<SquidDbContext, int?>(async db => (await db.Set<Machine>().AsNoTracking().SingleAsync(x => x.Id == machineId)).MachinePolicyId);

    private async Task<int?> MachineIdNamedAsync(string name) => await Run<SquidDbContext, int?>(async db => (await db.Set<Machine>().AsNoTracking().SingleOrDefaultAsync(x => x.Name == name))?.Id);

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
        var (defaultPolicy, sharedTeam, sharedAssignment, sharedAssignmentRole) = await SeedSharedAsync();

        await GrantCallersAsync();

        return new World(one, two, defaultPolicy, sharedTeam, sharedAssignment, sharedAssignmentRole);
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
            var machine = await builder.CreateMachineAsync(environment.Id, $"Machine {spaceId}");
            var libraryVariableSet = await AddAsync(db, new LibraryVariableSet { Name = $"Library {spaceId}", VariableSetId = librarySet.Id, ContentType = "Variables", Json = string.Empty, SpaceId = spaceId, CreatedDate = now, LastModifiedDate = now });

            librarySet.OwnerId = libraryVariableSet.Id;

            foreach (var row in new object[] { lifecycle, group, environment, project, librarySet, machine }) db.Entry(row).Property("SpaceId").CurrentValue = spaceId;
            foreach (var channel in db.Set<Channel>().Where(c => c.ProjectId == project.Id)) channel.SpaceId = spaceId;

            await db.SaveChangesAsync();

            space = new Space(spaceId, lifecycle.Id, account.Id, certificate.Id, feed.Id, policy.Id, tag.Id, team.Id, assignment.Id, librarySet.Id, libraryVariableSet.Id, group.Id, project.Id, environment.Id, machine.Id);
        });

        return space;
    }

    // The shared team holds a role at system level, as the built-in administrators team does.
    private async Task<(int DefaultPolicy, int SharedTeam, int SharedAssignment, int SharedAssignmentRole)> SeedSharedAsync()
    {
        (int, int, int, int) shared = default;

        await Run<SquidDbContext>(async db =>
        {
            var now = Microseconds(DateTimeOffset.UtcNow);
            // The data seeders run when the container starts, so the first test of the class finds space 1's default policy already there.
            var policy = await db.Set<MachinePolicy>().SingleOrDefaultAsync(p => p.SpaceId == 1 && p.IsDefault) ?? await AddAsync(db, new MachinePolicy { Name = "Default Machine Policy", SpaceId = 1, IsDefault = true, CreatedDate = now, LastModifiedDate = now });
            var team = await AddAsync(db, new Team { Name = "Shared team", SpaceId = 0 });
            var role = await AddAsync(db, new UserRole { Name = "Shared team role", IsBuiltIn = false });
            var assignment = await AddAsync(db, new ScopedUserRole { TeamId = team.Id, UserRoleId = role.Id, SpaceId = null });

            shared = (policy.Id, team.Id, assignment.Id, role.Id);
        });

        await Run<IUserRoleDataProvider>(roles => roles.SetPermissionsAsync(shared.Item4, [nameof(Permission.ProjectView)]));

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
            await GrantAsync(teams, scopedRoles, Caller.SystemLevel, everything, [null]);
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
