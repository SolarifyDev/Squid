using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Persistence.Entities.Events;
using Squid.Core.Services.Authorization;
using Squid.Core.Services.Authorization.Exceptions;
using Squid.Core.Services.Authorization.Scopes;
using Squid.Core.Services.Deployments.Interruptions;
using Squid.Core.Services.Identity;
using Squid.Core.Services.Teams;
using Squid.IntegrationTests.Helpers;
using Squid.Message.Commands.Deployments.Channel;
using Squid.Message.Commands.Deployments.Deployment;
using Squid.Message.Commands.Deployments.Environment;
using Squid.Message.Commands.Deployments.Interruption;
using Squid.Message.Commands.Deployments.Process.Step;
using Squid.Message.Commands.Deployments.Project;
using Squid.Message.Commands.Deployments.ProjectGroup;
using Squid.Message.Enums;
using Squid.Message.Enums.Deployments;
using Squid.Message.Enums.Events;
using Squid.Message.Models.Deployments.Project;
using Squid.Message.Requests.Deployments.Channel;
using Squid.Message.Requests.Deployments.Deployment;
using Squid.Message.Requests.Deployments.Environment;
using Squid.Message.Requests.Deployments.Process;
using Squid.Message.Requests.Deployments.Process.Step;
using Squid.Message.Requests.Deployments.Project;
using Squid.Message.Requests.Deployments.ProjectGroup;
using Squid.Message.Requests.Deployments.Release;
using Squid.Message.Requests.Deployments.ServerTask;
using Squid.Message.Requests.Deployments.Variable;
using Squid.Message.Requests.Events;
using Squid.Message.Requests.Machines;
using DeploymentEnvironment = Squid.Core.Persistence.Entities.Deployments.Environment;

namespace Squid.IntegrationTests.Services.Authorization;

/// <summary>
/// Role scopes enforced through the REAL mediator pipeline (space scope + authorization middleware + handlers + list queries) on REAL
/// Postgres. World: project P1 in group GA and project P2 in group GB; environments Staging (S) and Production (P); each project has a
/// process with a step, a channel, a release, a variable set, deployments with their server tasks and events; machines in S and in P.
/// Callers hold every permission except AdministerSystem, through one role whose scope differs:
/// Unrestricted (none), Project (P1), Environment (S), Group (GA), Combined (P1 × S), plus the internal (job) caller.
/// </summary>
public partial class RoleScopeEnforcementIntegrationTests : IntegrationTestBase<RoleScopeEnforcementIntegrationTests>
{
    public enum Caller { Unrestricted, Project, Environment, Group, Combined, Internal, SpaceOneOnly }

    private static readonly Caller[] ScopedCallers = [Caller.Unrestricted, Caller.Project, Caller.Environment, Caller.Group, Caller.Combined];

    private sealed record World(int GroupA, int GroupB, int Staging, int Production, int Project1, int Project2, int Process1, int Process2, int Step2, int Channel1, int Channel2, int Release1, int Release2, int Deployment1S, int Deployment1P, int Deployment2P, int Task1S, int Task1P, int Task2P, int HealthTask, int VariableSet1, int VariableSet2, int LibrarySet, int MachineS, int MachineP, int Interruption2, long Event1S, long Event2P, long EventUnbound);

    public RoleScopeEnforcementIntegrationTests() : base("RoleScopeEnforcement", "squid_it_role_scope_enforcement")
    {
    }

    // Expected outcome per caller, in the order Unrestricted, Project, Environment, Group, Combined: Y = authorized, N = 403.
    private static readonly Dictionary<string, (string Expected, Func<IMediator, World, Task> Send)> Cases = new()
    {
        ["Project P1"] = ("YYYYY", (m, w) => m.RequestAsync<GetProjectRequest, GetProjectResponse>(new GetProjectRequest { SpaceId = 1, Id = w.Project1 })),
        ["Project P2"] = ("YNYNN", (m, w) => m.RequestAsync<GetProjectRequest, GetProjectResponse>(new GetProjectRequest { SpaceId = 1, Id = w.Project2 })),
        ["Missing project"] = ("YYYYY", (m, _) => m.RequestAsync<GetProjectRequest, GetProjectResponse>(new GetProjectRequest { SpaceId = 1, Id = 987654 })),
        ["Project group GA"] = ("YNYYN", (m, w) => m.SendAsync<DeleteProjectGroupsCommand, DeleteProjectGroupsResponse>(new DeleteProjectGroupsCommand { SpaceId = 1, Ids = [w.GroupA] })),
        ["Project group GB"] = ("YNYNN", (m, w) => m.SendAsync<DeleteProjectGroupsCommand, DeleteProjectGroupsResponse>(new DeleteProjectGroupsCommand { SpaceId = 1, Ids = [w.GroupB] })),
        ["Read project group GA"] = ("YNYYN", (m, w) => m.RequestAsync<GetProjectGroupRequest, GetProjectGroupResponse>(new GetProjectGroupRequest { SpaceId = 1, Id = w.GroupA })),
        ["Read project group GB"] = ("YNYNN", (m, w) => m.RequestAsync<GetProjectGroupRequest, GetProjectGroupResponse>(new GetProjectGroupRequest { SpaceId = 1, Id = w.GroupB })),
        ["Read environment S"] = ("YYYYY", (m, w) => m.RequestAsync<GetEnvironmentRequest, GetEnvironmentResponse>(new GetEnvironmentRequest { SpaceId = 1, Id = w.Staging })),
        ["Read environment P"] = ("YYNYN", (m, w) => m.RequestAsync<GetEnvironmentRequest, GetEnvironmentResponse>(new GetEnvironmentRequest { SpaceId = 1, Id = w.Production })),
        ["Environment S"] = ("YYYYY", (m, w) => m.SendAsync<DeleteEnvironmentsCommand, DeleteEnvironmentsResponse>(new DeleteEnvironmentsCommand { SpaceId = 1, Ids = [w.Staging] })),
        ["Environment P"] = ("YYNYN", (m, w) => m.SendAsync<DeleteEnvironmentsCommand, DeleteEnvironmentsResponse>(new DeleteEnvironmentsCommand { SpaceId = 1, Ids = [w.Production] })),
        ["Environments S and P"] = ("YYNYN", (m, w) => m.SendAsync<DeleteEnvironmentsCommand, DeleteEnvironmentsResponse>(new DeleteEnvironmentsCommand { SpaceId = 1, Ids = [w.Staging, w.Production] })),
        ["Release of P2"] = ("YNYNN", (m, w) => m.RequestAsync<GetReleaseDetailRequest, GetReleaseDetailResponse>(new GetReleaseDetailRequest { SpaceId = 1, ReleaseId = w.Release2 })),
        ["Deployment P1/S"] = ("YYYYY", (m, w) => m.RequestAsync<GetDeploymentRequest, GetDeploymentResponse>(new GetDeploymentRequest { SpaceId = 1, Id = w.Deployment1S })),
        ["Deployment P1/P"] = ("YYNYN", (m, w) => m.RequestAsync<GetDeploymentRequest, GetDeploymentResponse>(new GetDeploymentRequest { SpaceId = 1, Id = w.Deployment1P })),
        ["Deployment P2/P"] = ("YNNNN", (m, w) => m.RequestAsync<GetDeploymentRequest, GetDeploymentResponse>(new GetDeploymentRequest { SpaceId = 1, Id = w.Deployment2P })),
        ["Process of P2"] = ("YNYNN", (m, w) => m.RequestAsync<GetDeploymentProcessRequest, GetDeploymentProcessResponse>(new GetDeploymentProcessRequest { SpaceId = 1, Id = w.Process2 })),
        ["Step of P2"] = ("YNYNN", (m, w) => m.RequestAsync<GetDeploymentStepRequest, GetDeploymentStepResponse>(new GetDeploymentStepRequest { SpaceId = 1, Id = w.Step2 })),
        ["Channel of P2"] = ("YNYNN", (m, w) => m.SendAsync<DeleteChannelsCommand, DeleteChannelsResponse>(new DeleteChannelsCommand { SpaceId = 1, Ids = [w.Channel2] })),
        ["Task P1/P"] = ("YYNYN", (m, w) => m.RequestAsync<GetServerTaskRequest, GetServerTaskResponse>(new GetServerTaskRequest { TaskId = w.Task1P })),
        ["Task P2/P"] = ("YNNNN", (m, w) => m.RequestAsync<GetServerTaskRequest, GetServerTaskResponse>(new GetServerTaskRequest { TaskId = w.Task2P })),
        ["Health-check task"] = ("YYYYY", (m, w) => m.RequestAsync<GetServerTaskRequest, GetServerTaskResponse>(new GetServerTaskRequest { TaskId = w.HealthTask })),
        ["Variable set of P2"] = ("YNYNN", (m, w) => m.RequestAsync<GetVariableSetRequest, GetVariableSetResponse>(new GetVariableSetRequest { SpaceId = 1, Id = w.VariableSet2 })),
        ["Library variable set"] = ("YYYYY", (m, w) => m.RequestAsync<GetVariableSetRequest, GetVariableSetResponse>(new GetVariableSetRequest { SpaceId = 1, Id = w.LibrarySet })),
        ["Read channel of P2"] = ("YNYNN", (m, w) => m.RequestAsync<GetChannelRequest, GetChannelResponse>(new GetChannelRequest { SpaceId = 1, Id = w.Channel2 })),
        ["Read variable set of P2"] = ("YNYNN", (m, w) => m.RequestAsync<GetVariableSetDetailRequest, GetVariableSetDetailResponse>(new GetVariableSetDetailRequest { SpaceId = 1, Id = w.VariableSet2 })),
        ["Read library variable set"] = ("YYYYY", (m, w) => m.RequestAsync<GetVariableSetDetailRequest, GetVariableSetDetailResponse>(new GetVariableSetDetailRequest { SpaceId = 1, Id = w.LibrarySet })),
        ["Steps of P2's process"] = ("YNYNN", (m, w) => m.RequestAsync<ListDeploymentStepsRequest, ListDeploymentStepsResponse>(new ListDeploymentStepsRequest { SpaceId = 1, ProcessId = w.Process2 })),
        ["Step of P2 read under P1's process"] = ("YNYNN", (m, w) => m.RequestAsync<GetDeploymentStepRequest, GetDeploymentStepResponse>(new GetDeploymentStepRequest { SpaceId = 1, Id = w.Step2, ProcessId = w.Process1 })),
        ["Step order of P2's process"] = ("YNYNN", (m, w) => m.SendAsync<UpdateDeploymentStepOrderCommand, UpdateDeploymentStepOrderResponse>(new UpdateDeploymentStepOrderCommand { SpaceId = 1, ProcessId = w.Process2, StepOrders = [new StepOrderItem { StepId = w.Step2, StepOrder = 1 }] })),
        ["Machine in P"] = ("YYNYN", (m, w) => m.RequestAsync<GetUpgradeInfoRequest, GetUpgradeInfoResponse>(new GetUpgradeInfoRequest { SpaceId = 1, MachineId = w.MachineP })),
        ["Interruption of P2/P"] = ("YNNNN", (m, w) => m.SendAsync<SubmitInterruptionCommand, SubmitInterruptionResponse>(new SubmitInterruptionCommand { SpaceId = 1, InterruptionId = w.Interruption2, Values = new Dictionary<string, string> { ["Result"] = "Proceed" } })),
        ["Deploy R1 to S"] = ("YYYYY", (m, w) => m.SendAsync<CreateDeploymentCommand, CreateDeploymentResponse>(new CreateDeploymentCommand { SpaceId = 1, ReleaseId = w.Release1, EnvironmentId = w.Staging })),
        ["Deploy R1 to P"] = ("YYNYN", (m, w) => m.SendAsync<CreateDeploymentCommand, CreateDeploymentResponse>(new CreateDeploymentCommand { SpaceId = 1, ReleaseId = w.Release1, EnvironmentId = w.Production })),
        ["Deploy R2 to S"] = ("YNYNN", (m, w) => m.SendAsync<CreateDeploymentCommand, CreateDeploymentResponse>(new CreateDeploymentCommand { SpaceId = 1, ReleaseId = w.Release2, EnvironmentId = w.Staging })),
        ["Events of P2"] = ("YNYNN", (m, w) => m.RequestAsync<GetEventsRequest, GetEventsResponse>(new GetEventsRequest { SpaceId = 1, ProjectId = w.Project2 })),
        ["Task list of P2"] = ("YNYNN", (m, w) => m.RequestAsync<GetServerTaskListRequest, GetServerTaskListResponse>(new GetServerTaskListRequest { ProjectId = w.Project2 }))
    };

    public static TheoryData<string, Caller> CommandMatrix()
    {
        var data = new TheoryData<string, Caller>();

        foreach (var name in Cases.Keys)
        foreach (var caller in ScopedCallers)
            data.Add(name, caller);

        return data;
    }

    [Theory]
    [MemberData(nameof(CommandMatrix))]
    public async Task Message_IsAuthorizedOnlyWithinTheCallersScope(string caseName, Caller caller)
    {
        var world = await SeedAsync();
        var (expected, send) = Cases[caseName];
        var expectAuthorized = expected[Array.IndexOf(ScopedCallers, caller)] == 'Y';

        var denied = await IsDeniedAsync(caller, mediator => send(mediator, world));

        denied.ShouldBe(!expectAuthorized, customMessage: $"{caseName} as {caller}");
    }

    public static TheoryData<string> CasesOfProject2 => new(Cases.Keys.Where(name => name.Contains("P2", StringComparison.Ordinal) || name.Contains("R2", StringComparison.Ordinal)));

    /// <summary>
    /// Deleting a project keeps what it holds, and who may reach that does not change: P2's releases, channel, process, deployments and
    /// variables, and the id of P2 itself, answer every caller as they did while P2 existed.
    /// </summary>
    [Theory]
    [MemberData(nameof(CasesOfProject2))]
    public async Task WhatADeletedProjectLeft_StaysWithinTheSameScopes(string caseName)
    {
        var world = await SeedAsync();
        await DeleteProjectAsync(world.Project2);
        var (expected, send) = Cases[caseName];

        // The refused callers first: an authorized one may change what the case names.
        foreach (var (caller, authorized) in ScopedCallers.Select((caller, i) => (caller, expected[i] == 'Y')).OrderBy(c => c.Item2))
            (await IsDeniedAsync(caller, mediator => send(mediator, world))).ShouldBe(!authorized, customMessage: $"{caseName} as {caller}, once P2 is deleted");
    }

    // Deleted as an operator does, then asked for by a server that never saw the project: another process, or this one after a restart.
    private async Task DeleteProjectAsync(int projectId)
    {
        await Run<IMediator>(m => m.SendAsync<DeleteProjectsCommand, DeleteProjectsResponse>(new DeleteProjectsCommand { SpaceId = 1, Ids = [projectId] }), AsCaller(Caller.Internal));
        await Run<IResourceSpaceCache>(spaces => { spaces.Clear(); return Task.CompletedTask; });
    }

    [Theory]
    [MemberData(nameof(InternalCases))]
    public async Task InternalCaller_IsNeverRefused(string caseName)
    {
        var world = await SeedAsync();

        (await IsDeniedAsync(Caller.Internal, mediator => Cases[caseName].Send(mediator, world))).ShouldBeFalse();
    }

    public static TheoryData<string> InternalCases => new(Cases.Keys);

    public static TheoryData<Caller> AllCallers => new([.. ScopedCallers, Caller.Internal]);

    /// <summary>
    /// Included library variable sets are ids of the space's library sets, a different table from variable sets: a number that happens
    /// to equal another project's variable set must not make a project-scoped caller's edit of their own project look out of scope.
    /// </summary>
    [Fact]
    public async Task ProjectScopedCaller_EditingTheirProject_WithALibrarySetWhoseIdMatchesAnotherProjectsVariableSet_Succeeds()
    {
        var w = await SeedAsync();
        await AddLibrarySetsUpToAsync(w.VariableSet2);
        var project = await Run<SquidDbContext, Project>(db => db.Set<Project>().AsNoTracking().SingleAsync(p => p.Id == w.Project1));
        var edit = new UpdateProjectCommand { Id = project.Id, Project = new CreateOrUpdateProjectModel { Name = project.Name, Slug = project.Slug, ProjectGroupId = project.ProjectGroupId, LifecycleId = project.LifecycleId, Json = "{}", SpaceId = 1, IncludedLibraryVariableSetIds = [w.VariableSet2] } };

        var outcome = await Record.ExceptionAsync(() => AsAsync(Caller.Project, m => m.SendAsync<UpdateProjectCommand, UpdateProjectResponse>(edit)));

        outcome.ShouldBeNull($"the project-scoped caller's edit of their own project was refused: {outcome}");
    }

    /// <summary>
    /// The space a permission is evaluated in is the one the message names (body or query), and a caller whose only role is in space 1 is
    /// refused when the message names space 2, for a command and for a list. (The X-Space-Id header only fills a SpaceId the message left
    /// empty, so these are the values an attacker controls.)
    /// </summary>
    [Fact]
    public async Task CallerWithRolesOnlyInSpaceOne_NamingSpaceTwoInTheMessage_IsRefused()
    {
        var w = await SeedAsync();

        (await IsDeniedAsync(Caller.SpaceOneOnly, m => m.SendAsync<DeleteEnvironmentsCommand, DeleteEnvironmentsResponse>(new DeleteEnvironmentsCommand { SpaceId = 2, Ids = [w.Staging] }))).ShouldBeTrue("command naming space 2 in its body");
        (await IsDeniedAsync(Caller.SpaceOneOnly, m => m.RequestAsync<GetProjectsRequest, GetProjectsResponse>(new GetProjectsRequest { SpaceId = 2, PageIndex = 1, PageSize = 50 }))).ShouldBeTrue("list naming space 2 in its query");
        (await IsDeniedAsync(Caller.SpaceOneOnly, m => m.RequestAsync<GetProjectsRequest, GetProjectsResponse>(new GetProjectsRequest { SpaceId = 1, PageIndex = 1, PageSize = 50 }))).ShouldBeFalse("the same list in the caller's own space");
    }

    /// <summary>
    /// The administrator override (approving an interruption whose responsible team the caller is not in) honours the caller's scope on the
    /// interruption's deployment — project, its project group and environment — for every kind of scoped override holder.
    /// </summary>
    [Theory]
    [InlineData(Caller.Unrestricted, true, true)]
    [InlineData(Caller.Project, true, false)]
    [InlineData(Caller.Environment, true, false)]
    [InlineData(Caller.Group, true, false)]
    [InlineData(Caller.Combined, true, false)]
    public async Task InterruptionOverride_HonoursTheHoldersScopeOnTheDeployment(Caller caller, bool overrideOnP1Staging, bool overrideOnP2Production)
    {
        var w = await SeedAsync();
        var onP1Staging = await TeamInterruptionAsync(w.Task1S, w.Deployment1S);
        var onP2Production = await TeamInterruptionAsync(w.Task2P, w.Deployment2P);

        var first = await Run<IInterruptionAuthorizationService, InterruptionAccess>(s => s.GetAccessAsync(onP1Staging, UserIdOf(caller)));
        var second = await Run<IInterruptionAuthorizationService, InterruptionAccess>(s => s.GetAccessAsync(onP2Production, UserIdOf(caller)));

        first.ShouldBe(overrideOnP1Staging ? InterruptionAccess.AdministratorOverride : InterruptionAccess.Denied, customMessage: $"{caller} on P1/Staging");
        second.ShouldBe(overrideOnP2Production ? InterruptionAccess.AdministratorOverride : InterruptionAccess.Denied, customMessage: $"{caller} on P2/Production");
    }

    // An interruption assigned to a team nobody is in, so only the override can act on it.
    private async Task<DeploymentInterruption> TeamInterruptionAsync(int taskId, int deploymentId)
    {
        DeploymentInterruption interruption = null;

        await Run<ITeamDataProvider, SquidDbContext>(async (teams, db) =>
        {
            var approvers = new Team { Name = $"approvers-{deploymentId}", SpaceId = 1 };
            await teams.AddAsync(approvers);

            interruption = await AddAsync(db, new DeploymentInterruption { ServerTaskId = taskId, DeploymentId = deploymentId, InterruptionType = InterruptionType.ManualIntervention, StepName = "Approve", ActionName = "Approve", SpaceId = 1, ResponsibleTeamIds = approvers.Id.ToString() });
        });

        return interruption;
    }

    [Theory]
    [MemberData(nameof(AllCallers))]
    public async Task Lists_ShowOnlyInScopeItems_AndCountTheFilteredSet(Caller caller)
    {
        var w = await SeedAsync();
        var expected = ExpectedLists(w, caller);

        var projects = await AsAsync(caller, m => m.RequestAsync<GetProjectsRequest, GetProjectsResponse>(new GetProjectsRequest { SpaceId = 1, PageIndex = 1, PageSize = 50 }));
        var groups = await AsAsync(caller, m => m.RequestAsync<GetProjectGroupsRequest, GetProjectGroupsResponse>(new GetProjectGroupsRequest { SpaceId = 1, PageIndex = 1, PageSize = 50 }));
        var environments = await AsAsync(caller, m => m.RequestAsync<GetEnvironmentsRequest, GetEnvironmentsResponse>(new GetEnvironmentsRequest { SpaceId = 1, PageIndex = 1, PageSize = 50 }));
        var machines = await AsAsync(caller, m => m.RequestAsync<GetMachinesRequest, GetMachinesResponse>(new GetMachinesRequest { SpaceId = 1, PageIndex = 1, PageSize = 50 }));
        var channels = await AsAsync(caller, m => m.RequestAsync<GetChannelsRequest, GetChannelsResponse>(new GetChannelsRequest { SpaceId = 1, PageIndex = 1, PageSize = 50 }));
        var variableSets = await AsAsync(caller, m => m.RequestAsync<GetVariableSetsRequest, GetVariableSetsResponse>(new GetVariableSetsRequest { SpaceId = 1, PageIndex = 1, PageSize = 50 }));
        var tasks = await AsAsync(caller, m => m.RequestAsync<GetServerTaskListRequest, GetServerTaskListResponse>(new GetServerTaskListRequest { ProjectId = w.Project1, PageIndex = 1, PageSize = 50 }));
        var events = await AsAsync(caller, m => m.RequestAsync<GetEventsRequest, GetEventsResponse>(new GetEventsRequest { SpaceId = 1, Take = 50 }));

        var canonicalProjects = await AsAsync(caller, m => m.RequestAsync<ListProjectsRequest, ListProjectsResponse>(new ListProjectsRequest { SpaceId = 1, Take = 50 }));
        var canonicalGroups = await AsAsync(caller, m => m.RequestAsync<ListProjectGroupsRequest, ListProjectGroupsResponse>(new ListProjectGroupsRequest { SpaceId = 1, Take = 50 }));
        var canonicalEnvironments = await AsAsync(caller, m => m.RequestAsync<ListEnvironmentsRequest, ListEnvironmentsResponse>(new ListEnvironmentsRequest { SpaceId = 1, Take = 50 }));

        canonicalProjects.Data.Items.Select(p => p.Id).ShouldBe(expected.Projects, ignoreOrder: true);
        canonicalProjects.Data.TotalCount.ShouldBe(expected.Projects.Length);
        canonicalGroups.Data.Items.Select(g => g.Id).ShouldBe(expected.Groups, ignoreOrder: true);
        canonicalGroups.Data.TotalCount.ShouldBe(expected.Groups.Length);
        canonicalEnvironments.Data.Items.Select(e => e.Id).ShouldBe(expected.Environments, ignoreOrder: true);
        canonicalEnvironments.Data.TotalCount.ShouldBe(expected.Environments.Length);
        projects.Data.Projects.Select(p => p.Id).ShouldBe(expected.Projects, ignoreOrder: true);
        projects.Data.Count.ShouldBe(expected.Projects.Length);
        groups.Data.ProjectGroups.Select(g => g.Id).ShouldBe(expected.Groups, ignoreOrder: true);
        groups.Data.Count.ShouldBe(expected.Groups.Length);
        environments.Data.Environments.Select(e => e.Id).ShouldBe(expected.Environments, ignoreOrder: true);
        environments.Data.Count.ShouldBe(expected.Environments.Length);
        machines.Data.Machines.Select(x => x.Id).ShouldBe(expected.Machines, ignoreOrder: true);
        machines.Data.Count.ShouldBe(expected.Machines.Length);
        channels.Data.Channels.Select(c => c.Id).ShouldBe(expected.Channels, ignoreOrder: true);
        channels.Data.Count.ShouldBe(expected.Channels.Length);
        variableSets.Data.VariableSets.Select(v => v.Id).ShouldBe(expected.VariableSets, ignoreOrder: true);
        variableSets.Data.Count.ShouldBe(expected.VariableSets.Length);
        tasks.Data.Items.Select(t => t.Id).ShouldBe(expected.Tasks, ignoreOrder: true);
        tasks.Data.TotalCount.ShouldBe(expected.Tasks.Length);
        // Seeding also records audit events of its own; only the three seeded placements are asserted.
        events.Data.Events.Select(e => e.Id).Where(id => id == w.Event1S || id == w.Event2P || id == w.EventUnbound).ShouldBe(expected.Events, ignoreOrder: true);
        events.Data.Events.ShouldAllBe(e => VisibleEvent(caller, w, e.ProjectId, e.EnvironmentId), customMessage: "an audit event bound to an out-of-scope project or environment leaked");
    }

    [Theory]
    [MemberData(nameof(AllCallers))]
    public async Task Summaries_ShowOnlyInScopeProjectsEnvironmentsAndDeployments(Caller caller)
    {
        var w = await SeedAsync();
        var expected = ExpectedLists(w, caller);

        var summary = await AsAsync(caller, m => m.RequestAsync<GetProjectSummariesRequest, GetProjectSummariesResponse>(new GetProjectSummariesRequest { SpaceId = 1 }));

        summary.Data.Groups.SelectMany(g => g.Projects).Select(p => p.Id).ShouldBe(expected.Projects, ignoreOrder: true);
        summary.Data.Environments.Select(e => e.Id).ShouldBe(expected.Environments, ignoreOrder: true);
        summary.Data.Items.Select(i => i.DeploymentId).ShouldBe(expected.Deployments, ignoreOrder: true);
    }

    [Theory]
    [MemberData(nameof(AllCallers))]
    public async Task CanonicalChannelVariableSetAndProcessLists_ShowOnlyInScopeItems_AndCountTheFilteredSet(Caller caller)
    {
        var w = await SeedAsync();
        var expected = ExpectedLists(w, caller);
        var expectedProcesses = await Run<SquidDbContext, int[]>(db => db.Set<DeploymentProcess>().Where(p => p.SpaceId == 1 && expected.Projects.Contains(p.ProjectId)).Select(p => p.Id).ToArrayAsync());

        var channels = await AsAsync(caller, m => m.RequestAsync<ListChannelsRequest, ListChannelsResponse>(new ListChannelsRequest { SpaceId = 1, Take = 50 }));
        var variableSets = await AsAsync(caller, m => m.RequestAsync<ListVariableSetsRequest, ListVariableSetsResponse>(new ListVariableSetsRequest { SpaceId = 1, Take = 50 }));
        var processes = await AsAsync(caller, m => m.RequestAsync<ListDeploymentProcessesRequest, ListDeploymentProcessesResponse>(new ListDeploymentProcessesRequest { SpaceId = 1, Take = 50 }));

        channels.Data.Items.Select(c => c.Id).ShouldBe(expected.Channels, ignoreOrder: true);
        channels.Data.TotalCount.ShouldBe(expected.Channels.Length);
        variableSets.Data.Items.Select(v => v.Id).ShouldBe(expected.VariableSets, ignoreOrder: true);
        variableSets.Data.TotalCount.ShouldBe(expected.VariableSets.Length);
        processes.Data.Items.Select(p => p.Id).ShouldBe(expectedProcesses, ignoreOrder: true);
        processes.Data.TotalCount.ShouldBe(expectedProcesses.Length);
    }

    [Theory]
    [InlineData(Caller.Environment, 1)]
    [InlineData(Caller.Project, 1)]
    public async Task Paging_CountsTheFilteredSet(Caller caller, int expectedCount)
    {
        await SeedAsync();

        var page = caller == Caller.Environment
            ? (await AsAsync(caller, m => m.RequestAsync<GetMachinesRequest, GetMachinesResponse>(new GetMachinesRequest { SpaceId = 1, PageIndex = 1, PageSize = 1 }))).Data.Count
            : (await AsAsync(caller, m => m.RequestAsync<GetProjectsRequest, GetProjectsResponse>(new GetProjectsRequest { SpaceId = 1, PageIndex = 1, PageSize = 1 }))).Data.Count;

        page.ShouldBe(expectedCount);
    }

    /// <summary>
    /// The non-breaking guarantee: a caller whose role carries no scope gets byte-identical list responses to the internal caller, whose
    /// path the scope filter never touches.
    /// </summary>
    [Fact]
    public async Task UnrestrictedCaller_ListsAreIdenticalToTheUnfilteredPath()
    {
        var w = await SeedAsync();
        var before = await VariableSetStateAsync();

        foreach (var (name, read) in ListReads(w))
        {
            var unrestricted = await read(Caller.Unrestricted);
            var unfiltered = await read(Caller.Internal);

            unrestricted.ShouldBe(unfiltered, customMessage: $"{name}: an unscoped role must see exactly what it saw before scopes were enforced");
        }

        (await VariableSetStateAsync()).ShouldBe(before, "the compared reads must write nothing; a read that writes returns its own clock's timestamp, which only matches the stored one by chance");
    }

    private Task<string> VariableSetStateAsync() => Run<SquidDbContext, string>(async db => JsonSerializer.Serialize(new { Sets = await db.Set<VariableSet>().AsNoTracking().OrderBy(v => v.Id).Select(v => new { v.Id, v.OwnerId, v.LastModifiedDate }).ToListAsync(), Libraries = await db.Set<LibraryVariableSet>().CountAsync() }));

    private IEnumerable<(string Name, Func<Caller, Task<string>> Read)> ListReads(World w)
    {
        yield return ("projects", c => JsonOf(c, m => m.RequestAsync<GetProjectsRequest, GetProjectsResponse>(new GetProjectsRequest { SpaceId = 1, PageIndex = 1, PageSize = 50 })));
        yield return ("project groups", c => JsonOf(c, m => m.RequestAsync<GetProjectGroupsRequest, GetProjectGroupsResponse>(new GetProjectGroupsRequest { SpaceId = 1, PageIndex = 1, PageSize = 50 })));
        yield return ("environments", c => JsonOf(c, m => m.RequestAsync<GetEnvironmentsRequest, GetEnvironmentsResponse>(new GetEnvironmentsRequest { SpaceId = 1, PageIndex = 1, PageSize = 50 })));
        yield return ("machines", c => JsonOf(c, m => m.RequestAsync<GetMachinesRequest, GetMachinesResponse>(new GetMachinesRequest { SpaceId = 1, PageIndex = 1, PageSize = 1 })));
        yield return ("channels", c => JsonOf(c, m => m.RequestAsync<GetChannelsRequest, GetChannelsResponse>(new GetChannelsRequest { SpaceId = 1, PageIndex = 1, PageSize = 50 })));
        yield return ("variable sets", c => JsonOf(c, m => m.RequestAsync<GetVariableSetsRequest, GetVariableSetsResponse>(new GetVariableSetsRequest { SpaceId = 1, PageIndex = 1, PageSize = 50 })));
        yield return ("tasks", c => JsonOf(c, m => m.RequestAsync<GetServerTaskListRequest, GetServerTaskListResponse>(new GetServerTaskListRequest { ProjectId = w.Project1, PageIndex = 1, PageSize = 50 })));
        yield return ("events", c => JsonOf(c, m => m.RequestAsync<GetEventsRequest, GetEventsResponse>(new GetEventsRequest { SpaceId = 1, Take = 50 })));
        yield return ("releases", c => JsonOf(c, m => m.RequestAsync<GetReleasesRequest, GetReleasesResponse>(new GetReleasesRequest { SpaceId = 1, ProjectId = w.Project1, PageIndex = 1, PageSize = 50 })));
        yield return ("summaries", c => JsonOf(c, m => m.RequestAsync<GetProjectSummariesRequest, GetProjectSummariesResponse>(new GetProjectSummariesRequest { SpaceId = 1 })));
        yield return ("project progression", c => JsonOf(c, m => m.RequestAsync<GetProjectProgressionRequest, GetProjectProgressionResponse>(new GetProjectProgressionRequest { SpaceId = 1, ProjectId = w.Project1 })));
        yield return ("release progression", c => JsonOf(c, m => m.RequestAsync<GetReleaseProgressionRequest, GetReleaseProgressionResponse>(new GetReleaseProgressionRequest { SpaceId = 1, ReleaseId = w.Release1 })));
    }

    private static bool VisibleEvent(Caller caller, World w, int? projectId, int? environmentId)
    {
        var projectVisible = projectId is null or <= 0 || caller is not (Caller.Project or Caller.Group or Caller.Combined) || projectId == w.Project1;
        var environmentVisible = environmentId is null or <= 0 || caller is not (Caller.Environment or Caller.Combined) || environmentId == w.Staging;

        return projectVisible && environmentVisible;
    }

    private sealed record ExpectedList(int[] Projects, int[] Groups, int[] Environments, int[] Machines, int[] Channels, int[] VariableSets, int[] Tasks, long[] Events, int[] Deployments);

    private static ExpectedList ExpectedLists(World w, Caller caller) => caller switch
    {
        Caller.Project => new([w.Project1], [w.GroupA], [w.Staging, w.Production], [w.MachineS, w.MachineP], [w.Channel1], [w.VariableSet1, w.LibrarySet], [w.Task1S, w.Task1P], [w.Event1S, w.EventUnbound], [w.Deployment1S, w.Deployment1P]),
        Caller.Environment => new([w.Project1, w.Project2], [w.GroupA, w.GroupB], [w.Staging], [w.MachineS], [w.Channel1, w.Channel2], [w.VariableSet1, w.VariableSet2, w.LibrarySet], [w.Task1S], [w.Event1S, w.EventUnbound], [w.Deployment1S]),
        Caller.Group => new([w.Project1], [w.GroupA], [w.Staging, w.Production], [w.MachineS, w.MachineP], [w.Channel1], [w.VariableSet1, w.LibrarySet], [w.Task1S, w.Task1P], [w.Event1S, w.EventUnbound], [w.Deployment1S, w.Deployment1P]),
        Caller.Combined => new([w.Project1], [w.GroupA], [w.Staging], [w.MachineS], [w.Channel1], [w.VariableSet1, w.LibrarySet], [w.Task1S], [w.Event1S, w.EventUnbound], [w.Deployment1S]),
        _ => new([w.Project1, w.Project2], [w.GroupA, w.GroupB], [w.Staging, w.Production], [w.MachineS, w.MachineP], [w.Channel1, w.Channel2], [w.VariableSet1, w.VariableSet2, w.LibrarySet], [w.Task1S, w.Task1P], [w.Event1S, w.Event2P, w.EventUnbound], [w.Deployment1S, w.Deployment1P, w.Deployment2P])
    };

    // ── Drivers ──────────────────────────────────────────────────────────────────────────────────

    private Task<bool> IsDeniedAsync(Caller caller, Func<IMediator, Task> send) => IsDeniedAsync(AsCaller(caller), send);

    private async Task<bool> IsDeniedAsync(Action<ContainerBuilder> asCaller, Func<IMediator, Task> send)
    {
        try
        {
            await Run<IMediator>(send, asCaller);
            return false;
        }
        catch (PermissionDeniedException)
        {
            return true;
        }
        catch (Exception ex) when (!RaisedByAuthorization(ex))
        {
            // Authorized: the handler ran and failed on its own terms (not found, invalid state, ...).
            return false;
        }
    }

    // Any other failure inside the authorization stage (a resolver query, the pipeline itself) is a defect, not an "authorized" answer.
    private static bool RaisedByAuthorization(Exception ex) => ThrowSite(ex).Contains("Squid.Core.Services.Authorization", StringComparison.Ordinal) || ThrowSite(ex).Contains("Squid.Core.Middlewares.Authorization", StringComparison.Ordinal);

    private static string ThrowSite(Exception ex) => ex.StackTrace?.Split('\n').FirstOrDefault(line => line.TrimStart().StartsWith("at Squid.", StringComparison.Ordinal)) ?? string.Empty;

    private async Task<T> AsAsync<T>(Caller caller, Func<IMediator, Task<T>> send) => await Run<IMediator, T>(send, AsCaller(caller));

    private async Task<string> JsonOf<T>(Caller caller, Func<IMediator, Task<T>> send) => JsonSerializer.Serialize(await AsAsync(caller, send));

    private static Action<ContainerBuilder> AsCaller(Caller caller) => builder => builder.RegisterInstance<ICurrentUser>(caller == Caller.Internal ? new InternalUser() : new ScopedCaller(UserIdOf(caller))).SingleInstance();

    private static int UserIdOf(Caller caller) => 7000 + (int)caller;

    private sealed class ScopedCaller(int id) : ICurrentUser
    {
        public int? Id => id;
        public string Name => $"scoped-{id}";
        public bool IsInternal => false;
    }

    // ── World ────────────────────────────────────────────────────────────────────────────────────

    private async Task<World> SeedAsync()
    {
        World world = null;

        await Run<IRepository, IUnitOfWork, SquidDbContext>(async (repository, unitOfWork, db) =>
        {
            var builder = new TestDataBuilder(repository, unitOfWork);
            var lifecycle = await builder.CreateLifecycleAsync();
            var groupA = await builder.CreateProjectGroupAsync("Group A");
            var groupB = await builder.CreateProjectGroupAsync("Group B");
            var staging = await builder.CreateEnvironmentAsync("Staging");
            var production = await builder.CreateEnvironmentAsync("Production");
            var project1 = await builder.CreateProjectAsync(0, 0, groupA.Id, lifecycle.Id, "Project One");
            var project2 = await builder.CreateProjectAsync(0, 0, groupB.Id, lifecycle.Id, "Project Two");

            var process1 = await AddAsync(db, new DeploymentProcess { ProjectId = project1.Id, Version = 1, SpaceId = 1, LastModifiedDate = DateTimeOffset.UtcNow });
            var process2 = await AddAsync(db, new DeploymentProcess { ProjectId = project2.Id, Version = 1, SpaceId = 1, LastModifiedDate = DateTimeOffset.UtcNow });
            var step2 = await builder.CreateDeploymentStepAsync(process2.Id, 1, "Step of P2");
            var channel1 = await db.Set<Channel>().SingleAsync(c => c.ProjectId == project1.Id);
            var channel2 = await db.Set<Channel>().SingleAsync(c => c.ProjectId == project2.Id);
            var release1 = await builder.CreateReleaseAsync(project1.Id, channel1.Id);
            var release2 = await builder.CreateReleaseAsync(project2.Id, channel2.Id);

            var task1S = await TaskAsync(builder, db, project1.Id, staging.Id);
            var task1P = await TaskAsync(builder, db, project1.Id, production.Id);
            var task2P = await TaskAsync(builder, db, project2.Id, production.Id);
            var healthTask = await builder.CreateServerTaskAsync();
            var deployment1S = await builder.CreateDeploymentAsync(project1.Id, staging.Id, release1.Id, task1S, channel1.Id);
            var deployment1P = await builder.CreateDeploymentAsync(project1.Id, production.Id, release1.Id, task1P, channel1.Id);
            var deployment2P = await builder.CreateDeploymentAsync(project2.Id, production.Id, release2.Id, task2P, channel2.Id);

            var variableSet1 = await builder.CreateVariableSetAsync(VariableSetOwnerType.Project, project1.Id);
            var variableSet2 = await builder.CreateVariableSetAsync(VariableSetOwnerType.Project, project2.Id);
            var librarySet = await builder.CreateVariableSetAsync(VariableSetOwnerType.LibraryVariableSet, 0);

            // Linked to its library record as a created library set is: an orphan would be repaired (written) by the first list read, so two reads would differ.
            await builder.UpdateVariableSetOwnerAsync(librarySet, (await builder.CreateLibraryVariableSetAsync(librarySet.Id)).Id);
            var machineS = await builder.CreateMachineAsync(staging.Id, "Machine S");
            var machineP = await builder.CreateMachineAsync(production.Id, "Machine P");
            var interruption2 = await AddAsync(db, new DeploymentInterruption { ServerTaskId = task2P, DeploymentId = deployment2P.Id, InterruptionType = InterruptionType.ManualIntervention, StepName = "Approve", ActionName = "Approve", SpaceId = 1 });

            var event1S = await AddAsync(db, Event(project1.Id, staging.Id));
            var event2P = await AddAsync(db, Event(project2.Id, production.Id));
            var eventUnbound = await AddAsync(db, Event(null, null));

            world = new World(groupA.Id, groupB.Id, staging.Id, production.Id, project1.Id, project2.Id, process1.Id, process2.Id, step2.Id, channel1.Id, channel2.Id, release1.Id, release2.Id, deployment1S.Id, deployment1P.Id, deployment2P.Id, task1S, task1P, task2P, healthTask.Id, variableSet1.Id, variableSet2.Id, librarySet.Id, machineS.Id, machineP.Id, interruption2.Id, event1S.Id, event2P.Id, eventUnbound.Id);
        });

        await GrantCallersAsync(world);

        return world;
    }

    private async Task GrantCallersAsync(World w)
    {
        await Run<ITeamDataProvider, IUserRoleDataProvider, IScopedUserRoleDataProvider>(async (teams, roles, scopedRoles) =>
        {
            var role = new UserRole { Name = "Everything but system administration", IsBuiltIn = false };
            await roles.AddAsync(role);
            await roles.SetPermissionsAsync(role.Id, Enum.GetValues<Permission>().Where(p => p != Permission.AdministerSystem).Select(p => p.ToString()).ToList());

            await GrantAsync(teams, scopedRoles, role.Id, Caller.Unrestricted, new RoleScope());
            await GrantAsync(teams, scopedRoles, role.Id, Caller.Project, new RoleScope(Projects: [w.Project1]));
            await GrantAsync(teams, scopedRoles, role.Id, Caller.Environment, new RoleScope(Environments: [w.Staging]));
            await GrantAsync(teams, scopedRoles, role.Id, Caller.Group, new RoleScope(Groups: [w.GroupA]));
            await GrantAsync(teams, scopedRoles, role.Id, Caller.Combined, new RoleScope(Projects: [w.Project1], Environments: [w.Staging]));
            await GrantAsync(teams, scopedRoles, role.Id, Caller.SpaceOneOnly, new RoleScope(SpaceId: 1));
        });
    }

    private sealed record RoleScope(List<int> Projects = null, List<int> Groups = null, List<int> Environments = null, int? SpaceId = null);

    private static async Task GrantAsync(ITeamDataProvider teams, IScopedUserRoleDataProvider scopedRoles, int roleId, Caller caller, RoleScope scope)
    {
        var team = new Team { Name = $"team-{caller}", SpaceId = 1 };
        await teams.AddAsync(team);
        await teams.AddMemberAsync(new TeamMember { TeamId = team.Id, UserId = UserIdOf(caller) });

        var scopedRole = new ScopedUserRole { TeamId = team.Id, UserRoleId = roleId, SpaceId = scope.SpaceId };
        await scopedRoles.AddAsync(scopedRole);

        if (scope.Projects != null) await scopedRoles.SetProjectScopeAsync(scopedRole.Id, scope.Projects);
        if (scope.Groups != null) await scopedRoles.SetProjectGroupScopeAsync(scopedRole.Id, scope.Groups);
        if (scope.Environments != null) await scopedRoles.SetEnvironmentScopeAsync(scopedRole.Id, scope.Environments);
    }

    private static async Task<int> TaskAsync(TestDataBuilder builder, SquidDbContext db, int projectId, int environmentId)
    {
        var task = await builder.CreateServerTaskAsync();

        task.ProjectId = projectId;
        task.EnvironmentId = environmentId;
        await db.SaveChangesAsync();

        return task.Id;
    }

    // A project may only include library sets of its own space, so the space is given library sets until one carries the wanted number.
    private Task AddLibrarySetsUpToAsync(int id) => Run<SquidDbContext>(async db =>
    {
        while (!await db.Set<LibraryVariableSet>().AnyAsync(l => l.Id == id))
        {
            if (await db.Set<LibraryVariableSet>().AnyAsync(l => l.Id > id))
                throw new InvalidOperationException($"Library set ids already passed {id}");

            await AddAsync(db, new LibraryVariableSet { Name = $"library-{Guid.NewGuid():N}", ContentType = "Variables", Json = string.Empty, SpaceId = 1, Version = 1 });
        }
    });

    private static async Task<T> AddAsync<T>(SquidDbContext db, T entity) where T : class
    {
        db.Set<T>().Add(entity);
        await db.SaveChangesAsync();

        return entity;
    }

    private static Event Event(int? projectId, int? environmentId) => new() { Category = EventCategory.DocumentCreated, SpaceId = 1, ProjectId = projectId, EnvironmentId = environmentId, Occurred = DateTimeOffset.UtcNow };
}
