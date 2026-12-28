using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Authorization;
using Squid.Core.Services.Authorization.Exceptions;
using Squid.Core.Services.Authorization.Scopes;
using Squid.Core.Services.DataSeeding;
using Squid.Core.Services.Deployments.Environments;
using Squid.Core.Services.Deployments.Process;
using Squid.Core.Services.Identity;
using Squid.Core.Services.Teams;
using Squid.IntegrationTests.Helpers;
using Squid.Message.Commands.Deployments.Channel;
using Squid.Message.Commands.Deployments.Deployment;
using Squid.Message.Commands.Deployments.Environment;
using Squid.Message.Commands.Deployments.Interruption;
using Squid.Message.Commands.Deployments.Process;
using Squid.Message.Commands.Deployments.Process.Step;
using Squid.Message.Commands.Deployments.Project;
using Squid.Message.Commands.Deployments.ProjectGroup;
using Squid.Message.Commands.Deployments.Release;
using Squid.Message.Commands.Deployments.ServerTask;
using Squid.Message.Commands.Deployments.Variable;
using Squid.Message.Commands.Machine;
using Squid.Message.Enums;
using Squid.Message.Enums.Deployments;
using Squid.Message.Models.Deployments.Project;
using Squid.Message.Models.Deployments.ProjectGroup;
using Squid.Message.Requests.Deployments.Channel;
using Squid.Message.Requests.Deployments.Deployment;
using Squid.Message.Requests.Deployments.Environment;
using Squid.Message.Requests.Deployments.Interruption;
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
/// A permission is evaluated in the space the resource belongs to, through the REAL mediator pipeline on REAL Postgres. World: spaces 1 and
/// 2, each with a project group, an environment, a project (process, step, channel, release, deployment with its task and interruption,
/// project variable set) and a machine. Callers hold every permission except AdministerSystem through one role: SpaceOne only in space 1,
/// BothSpaces in spaces 1 and 2; plus a system administrator and the internal (job) caller. Every resource kind is driven by id, read and write.
/// </summary>
public class CrossSpaceAuthorizationIntegrationTests : IntegrationTestBase<CrossSpaceAuthorizationIntegrationTests>
{
    public enum Caller { SpaceOne, BothSpaces, Administrator, Internal }

    public enum Outcome { Authorized, NotFound, Denied, BadRequest }

    private sealed record Space(int Id, int Group, int Environment, int Project, int Process, int Step, int Channel, int Release, int Deployment, int Task, int VariableSet, int Machine, int Interruption, int Lifecycle = 0);

    private sealed record World(Space One, Space Two);

    public CrossSpaceAuthorizationIntegrationTests() : base("CrossSpaceAuthorization", "squid_it_cross_space_authorization")
    {
    }

    // Every by-id message per resource kind; `named` is the space the message names (ignored by messages that carry none).
    private static readonly Dictionary<string, Func<IMediator, Space, int, Task>> ById = new()
    {
        ["read project"] = (m, s, named) => m.RequestAsync<GetProjectRequest, GetProjectResponse>(new GetProjectRequest { SpaceId = named, Id = s.Project }),
        ["write project"] = (m, s, named) => m.SendAsync<DeleteProjectsCommand, DeleteProjectsResponse>(new DeleteProjectsCommand { SpaceId = named, Ids = [s.Project] }),
        ["read project releases"] = (m, s, named) => m.RequestAsync<GetReleasesRequest, GetReleasesResponse>(new GetReleasesRequest { SpaceId = named, ProjectId = s.Project }),
        ["read project progression"] = (m, s, named) => m.RequestAsync<GetProjectProgressionRequest, GetProjectProgressionResponse>(new GetProjectProgressionRequest { SpaceId = named, ProjectId = s.Project }),
        ["write project group"] = (m, s, named) => m.SendAsync<DeleteProjectGroupsCommand, DeleteProjectGroupsResponse>(new DeleteProjectGroupsCommand { SpaceId = named, Ids = [s.Group] }),
        ["write environment"] = (m, s, named) => m.SendAsync<DeleteEnvironmentsCommand, DeleteEnvironmentsResponse>(new DeleteEnvironmentsCommand { SpaceId = named, Ids = [s.Environment] }),
        ["read release"] = (m, s, named) => m.RequestAsync<GetReleaseDetailRequest, GetReleaseDetailResponse>(new GetReleaseDetailRequest { SpaceId = named, ReleaseId = s.Release }),
        ["write release"] = (m, s, named) => m.SendAsync<DeleteReleaseCommand, DeleteReleaseResponse>(new DeleteReleaseCommand { SpaceId = named, ReleaseId = s.Release }),
        ["read deployment"] = (m, s, named) => m.RequestAsync<GetDeploymentRequest, GetDeploymentResponse>(new GetDeploymentRequest { SpaceId = named, Id = s.Deployment }),
        ["write deployment"] = (m, s, named) => m.SendAsync<CreateDeploymentCommand, CreateDeploymentResponse>(new CreateDeploymentCommand { SpaceId = named, ReleaseId = s.Release, EnvironmentId = s.Environment }),
        ["read process"] = (m, s, named) => m.RequestAsync<GetDeploymentProcessRequest, GetDeploymentProcessResponse>(new GetDeploymentProcessRequest { SpaceId = named, Id = s.Process }),
        ["write process"] = (m, s, named) => m.SendAsync<UpdateDeploymentProcessCommand, UpdateDeploymentProcessResponse>(new UpdateDeploymentProcessCommand { SpaceId = named, Id = s.Process, Name = "renamed" }),
        ["read step"] = (m, s, named) => m.RequestAsync<GetDeploymentStepRequest, GetDeploymentStepResponse>(new GetDeploymentStepRequest { SpaceId = named, Id = s.Step }),
        ["write step"] = (m, s, named) => m.SendAsync<DeleteDeploymentStepCommand, DeleteDeploymentStepResponse>(new DeleteDeploymentStepCommand { SpaceId = named, Ids = [s.Step] }),
        ["read channel"] = (m, s, named) => m.RequestAsync<GetReleasesRequest, GetReleasesResponse>(new GetReleasesRequest { SpaceId = named, ProjectId = s.Project, ChannelId = s.Channel }),
        ["write channel"] = (m, s, named) => m.SendAsync<DeleteChannelsCommand, DeleteChannelsResponse>(new DeleteChannelsCommand { SpaceId = named, Ids = [s.Channel] }),
        ["read task (global route)"] = (m, s, _) => m.RequestAsync<GetServerTaskLogsRequest, GetServerTaskLogsResponse>(new GetServerTaskLogsRequest { TaskId = s.Task }),
        ["read task progress (global route)"] = (m, s, _) => m.RequestAsync<WaitServerTaskProgressRequest, WaitServerTaskProgressResponse>(new WaitServerTaskProgressRequest { TaskId = s.Task, WaitSeconds = 1 }),
        ["write task (global route)"] = (m, s, _) => m.SendAsync<CancelServerTaskCommand, CancelServerTaskResponse>(new CancelServerTaskCommand { TaskId = s.Task }),
        ["read task interruptions"] = (m, s, named) => m.RequestAsync<GetPendingInterruptionsRequest, GetPendingInterruptionsResponse>(new GetPendingInterruptionsRequest { SpaceId = named, ServerTaskId = s.Task }),
        ["read variable set"] = (m, s, named) => m.RequestAsync<GetVariableSetRequest, GetVariableSetResponse>(new GetVariableSetRequest { SpaceId = named, Id = s.VariableSet }),
        ["write variable set"] = (m, s, named) => m.SendAsync<DeleteVariableSetCommand, DeleteVariableSetResponse>(new DeleteVariableSetCommand { SpaceId = named, Id = s.VariableSet }),
        ["read machine"] = (m, s, named) => m.RequestAsync<GetMachineConnectionLogRequest, GetMachineConnectionLogResponse>(new GetMachineConnectionLogRequest { SpaceId = named, MachineId = s.Machine }),
        ["write machine"] = (m, s, named) => m.SendAsync<DeleteMachinesCommand, DeleteMachinesResponse>(new DeleteMachinesCommand { SpaceId = named, Ids = [s.Machine] }),
        ["write interruption"] = (m, s, named) => m.SendAsync<TakeResponsibilityCommand, TakeResponsibilityResponse>(new TakeResponsibilityCommand { SpaceId = named, InterruptionId = s.Interruption })
    };

    private static bool NamesNoSpace(string caseName) => caseName.EndsWith("(global route)", StringComparison.Ordinal);

    public static TheoryData<string, int> ByIdInBothNamedSpaces()
    {
        var data = new TheoryData<string, int>();

        foreach (var name in ById.Keys)
        foreach (var named in new[] { 1, 2 })
            data.Add(name, named);

        return data;
    }

    /// <summary>
    /// The hole: a caller whose only role is in space 1 reaches a space-2 resource by id. Naming space 1 they are answered as if it did not
    /// exist; naming space 2 (where they hold nothing) they get the same permission-denied a missing id gets there; a message that names no
    /// space (the global task routes) evaluates with no roles at all for them, so it is denied.
    /// </summary>
    [Theory]
    [MemberData(nameof(ByIdInBothNamedSpaces))]
    public async Task SpaceOneCaller_ReachingASpaceTwoResourceById_IsRefused(string caseName, int named)
    {
        var w = await SeedAsync();

        var outcome = await OutcomeAsync(Caller.SpaceOne, m => ById[caseName](m, w.Two, named));

        outcome.ShouldBe(NamesNoSpace(caseName) || named == 2 ? Outcome.Denied : Outcome.NotFound, customMessage: $"{caseName} naming space {named}");
    }

    [Theory]
    [MemberData(nameof(ByIdInBothNamedSpaces))]
    public async Task CallerWithRolesInBothSpaces_ReachesASpaceTwoResource_WhicheverSpaceTheMessageNames(string caseName, int named)
    {
        var w = await SeedAsync();

        (await OutcomeAsync(Caller.BothSpaces, m => ById[caseName](m, w.Two, named))).ShouldBe(Outcome.Authorized, customMessage: $"{caseName} naming space {named}");
    }

    [Theory]
    [MemberData(nameof(ByIdInBothNamedSpaces))]
    public async Task Administrator_ReachesEverySpace(string caseName, int named)
    {
        var w = await SeedAsync();

        (await OutcomeAsync(Caller.Administrator, m => ById[caseName](m, w.Two, named))).ShouldBe(Outcome.Authorized, customMessage: $"{caseName} naming space {named}");
    }

    public static TheoryData<string> ByIdCases => new(ById.Keys);

    /// <summary>The caller's own space is untouched: every by-id message on a space-1 resource naming space 1 is authorized.</summary>
    [Theory]
    [MemberData(nameof(ByIdCases))]
    public async Task SpaceOneCaller_InTheirOwnSpace_IsAuthorized(string caseName)
    {
        var w = await SeedAsync();

        (await OutcomeAsync(Caller.SpaceOne, m => ById[caseName](m, w.One, 1))).ShouldBe(Outcome.Authorized, customMessage: caseName);
    }

    /// <summary>An id that matches nothing is left to the handler's own not-found answer, as before; only a resource of another space is refused by the pipeline.</summary>
    [Theory]
    [MemberData(nameof(ByIdCases))]
    public async Task SpaceOneCaller_MissingId_ReachesTheHandler(string caseName)
    {
        await SeedAsync();
        var missing = new Space(1, 987650, 987651, 987652, 987653, 987654, 987655, 987656, 987657, 987658, 987659, 987660, 987661);

        var outcome = await OutcomeAsync(Caller.SpaceOne, m => ById[caseName](m, missing, 1));

        outcome.ShouldBe(NamesNoSpace(caseName) ? Outcome.Denied : Outcome.Authorized, customMessage: caseName);
    }

    /// <summary>
    /// Deleting a project keeps its releases, channels, deployments, process and variables. They stay in the space it was in: a caller of
    /// another space is answered as if they did not exist, whether the message names one of them or the deleted project itself.
    /// </summary>
    [Fact]
    public async Task SpaceOneCaller_ReachingWhatADeletedProjectOfSpaceTwoLeft_IsRefused()
    {
        var w = await SeedAsync();
        await DeleteProjectAsync(w.Two);

        var outcomes = await OutcomesAsync(Caller.SpaceOne, w.Two, 1);

        outcomes.Where(o => o.Value != Outcome.NotFound).Select(o => $"{o.Key}: {o.Value}").ShouldBeEmpty("deleting a space-2 project opened what it left to a caller of space 1");
    }

    /// <summary>The non-breaking side: people of the space it was in reach what a deleted project left as before, whichever space the message names.</summary>
    [Theory]
    [InlineData(Caller.SpaceOne, 1, 1)]
    [InlineData(Caller.BothSpaces, 2, 1)]
    [InlineData(Caller.BothSpaces, 2, 2)]
    public async Task CallerOfItsSpace_StillReachesWhatADeletedProjectLeft(Caller caller, int spaceId, int named)
    {
        var w = await SeedAsync();
        var space = spaceId == 1 ? w.One : w.Two;
        await DeleteProjectAsync(space);

        var outcomes = await OutcomesAsync(caller, space, named);

        outcomes.Where(o => o.Value != Outcome.Authorized).Select(o => $"{o.Key}: {o.Value}").ShouldBeEmpty("deleting a project closed what it left to the people of its own space");
    }

    // Reads first: a write may remove what a later message names. The global task routes name no space, so they are not part of it.
    private async Task<Dictionary<string, Outcome>> OutcomesAsync(Caller caller, Space space, int named)
    {
        var outcomes = new Dictionary<string, Outcome>();

        foreach (var name in ById.Keys.Where(name => !NamesNoSpace(name)).OrderByDescending(name => name.StartsWith("read", StringComparison.Ordinal)))
            outcomes[name] = await OutcomeAsync(caller, m => ById[name](m, space, named));

        return outcomes;
    }

    // Deleted as an operator does, then asked for by a server that never saw the project: another process, or this one after a restart.
    private async Task DeleteProjectAsync(Space space)
    {
        await Run<IMediator>(m => m.SendAsync<DeleteProjectsCommand, DeleteProjectsResponse>(new DeleteProjectsCommand { SpaceId = space.Id, Ids = [space.Project] }), AsCaller(Caller.Internal));
        await Run<IResourceSpaceCache>(spaces => { spaces.Clear(); return Task.CompletedTask; });
    }

    // A create or update in space 1 that references a resource of space 2: one message, two spaces.
    private static readonly Dictionary<string, Func<IMediator, World, Task>> NestedForeign = new()
    {
        ["release of a space-1 project on a space-2 channel"] = (m, w) => m.SendAsync<CreateReleaseCommand, CreateReleaseResponse>(new CreateReleaseCommand { SpaceId = 1, ProjectId = w.One.Project, ChannelId = w.Two.Channel, Version = "9.9.9" }),
        ["deployment of a space-1 release to a space-2 environment"] = (m, w) => m.SendAsync<CreateDeploymentCommand, CreateDeploymentResponse>(new CreateDeploymentCommand { SpaceId = 1, ReleaseId = w.One.Release, EnvironmentId = w.Two.Environment }),
        ["space-1 machine moved into a space-2 environment"] = (m, w) => m.SendAsync<UpdateMachineCommand, UpdateMachineResponse>(new UpdateMachineCommand { SpaceId = 1, MachineId = w.One.Machine, EnvironmentIds = [w.Two.Environment] }),
        ["space-1 variable set handed to a space-2 project"] = (m, w) => m.SendAsync<UpdateVariableSetCommand, UpdateVariableSetResponse>(new UpdateVariableSetCommand { SpaceId = 1, Id = w.One.VariableSet, Name = "cross", OwnerType = VariableSetOwnerType.Project, OwnerId = w.Two.Project })
    };

    /// <summary>
    /// A create naming space 1 whose only declared resource (the project group) is in space 2: the space-1 caller holds nothing in space 2
    /// and is answered as if the group did not exist. (A caller holding the permission in both spaces is allowed: the named space is where
    /// the message writes and they hold the permission there.)
    /// </summary>
    [Fact]
    public async Task CreateInOwnSpace_UnderAParentOfAnotherSpace_IsRefused()
    {
        var w = await SeedAsync();

        var outcome = await OutcomeAsync(Caller.SpaceOne, m => m.SendAsync<CreateProjectCommand, CreateProjectResponse>(new CreateProjectCommand { Project = new CreateOrUpdateProjectModel { SpaceId = 1, Name = "cross", ProjectGroupId = w.Two.Group, LifecycleId = 1 } }));

        outcome.ShouldBe(Outcome.NotFound);
    }

    public static TheoryData<string, Caller> NestedForeignCases()
    {
        var data = new TheoryData<string, Caller>();

        foreach (var name in NestedForeign.Keys)
        foreach (var caller in new[] { Caller.SpaceOne, Caller.BothSpaces })
            data.Add(name, caller);

        return data;
    }

    /// <summary>Refused as not found for the space-1 caller and, as a message spanning two spaces, for the caller holding roles in both.</summary>
    [Theory]
    [MemberData(nameof(NestedForeignCases))]
    public async Task NestedIdOfAnotherSpace_InACreateOrUpdate_IsRefused(string caseName, Caller caller)
    {
        var w = await SeedAsync();

        (await OutcomeAsync(caller, m => NestedForeign[caseName](m, w))).ShouldBe(Outcome.NotFound, customMessage: caseName);
    }

    /// <summary>
    /// The non-breaking guarantee for a caller whose roles are in one space: their by-id reads of their own space are byte-identical to the
    /// internal caller's, whose path authorization never touches.
    /// </summary>
    [Fact]
    public async Task SpaceOneCaller_OwnSpaceReads_AreIdenticalToTheUnauthorizedPath()
    {
        var w = await SeedAsync();

        foreach (var (name, read) in OwnSpaceReads(w.One))
            (await read(Caller.SpaceOne)).ShouldBe(await read(Caller.Internal), customMessage: name);
    }

    private IEnumerable<(string Name, Func<Caller, Task<string>> Read)> OwnSpaceReads(Space s)
    {
        yield return ("project", c => JsonOf(c, m => m.RequestAsync<GetProjectRequest, GetProjectResponse>(new GetProjectRequest { SpaceId = 1, Id = s.Project })));
        yield return ("release", c => JsonOf(c, m => m.RequestAsync<GetReleaseDetailRequest, GetReleaseDetailResponse>(new GetReleaseDetailRequest { SpaceId = 1, ReleaseId = s.Release })));
        yield return ("deployment", c => JsonOf(c, m => m.RequestAsync<GetDeploymentRequest, GetDeploymentResponse>(new GetDeploymentRequest { SpaceId = 1, Id = s.Deployment })));
        yield return ("process", c => JsonOf(c, m => m.RequestAsync<GetDeploymentProcessRequest, GetDeploymentProcessResponse>(new GetDeploymentProcessRequest { SpaceId = 1, Id = s.Process })));
        yield return ("step", c => JsonOf(c, m => m.RequestAsync<GetDeploymentStepRequest, GetDeploymentStepResponse>(new GetDeploymentStepRequest { SpaceId = 1, Id = s.Step })));
        yield return ("releases of channel", c => JsonOf(c, m => m.RequestAsync<GetReleasesRequest, GetReleasesResponse>(new GetReleasesRequest { SpaceId = 1, ProjectId = s.Project, ChannelId = s.Channel })));
        yield return ("task logs", c => JsonOf(c, m => m.RequestAsync<GetServerTaskLogsRequest, GetServerTaskLogsResponse>(new GetServerTaskLogsRequest { TaskId = s.Task })));
        yield return ("task interruptions", c => JsonOf(c, m => m.RequestAsync<GetPendingInterruptionsRequest, GetPendingInterruptionsResponse>(new GetPendingInterruptionsRequest { SpaceId = 1, ServerTaskId = s.Task })));
        yield return ("variable set", c => JsonOf(c, m => m.RequestAsync<GetVariableSetRequest, GetVariableSetResponse>(new GetVariableSetRequest { SpaceId = 1, Id = s.VariableSet })));
        yield return ("machine log", c => JsonOf(c, m => m.RequestAsync<GetMachineConnectionLogRequest, GetMachineConnectionLogResponse>(new GetMachineConnectionLogRequest { SpaceId = 1, MachineId = s.Machine })));
    }

    /// <summary>Every list of a space-scoped kind, read by the space-1 caller in space 1, returns no row of space 2 (the list inventory).</summary>
    [Fact]
    public async Task Lists_InSpaceOne_ReturnNoRowOfSpaceTwo()
    {
        var w = await SeedAsync();
        var c = Caller.SpaceOne;

        Ids((await AsAsync(c, m => m.RequestAsync<GetProjectsRequest, GetProjectsResponse>(new GetProjectsRequest { SpaceId = 1, PageIndex = 1, PageSize = 50 }))).Data.Projects.Select(x => x.Id)).ShouldBe([w.One.Project]);
        Ids((await AsAsync(c, m => m.RequestAsync<GetProjectGroupsRequest, GetProjectGroupsResponse>(new GetProjectGroupsRequest { SpaceId = 1, PageIndex = 1, PageSize = 50 }))).Data.ProjectGroups.Select(x => x.Id)).ShouldNotContain(w.Two.Group);
        Ids((await AsAsync(c, m => m.RequestAsync<GetEnvironmentsRequest, GetEnvironmentsResponse>(new GetEnvironmentsRequest { SpaceId = 1, PageIndex = 1, PageSize = 50 }))).Data.Environments.Select(x => x.Id)).ShouldBe([w.One.Environment]);
        Ids((await AsAsync(c, m => m.RequestAsync<GetMachinesRequest, GetMachinesResponse>(new GetMachinesRequest { SpaceId = 1, PageIndex = 1, PageSize = 50 }))).Data.Machines.Select(x => x.Id)).ShouldBe([w.One.Machine]);
        Ids((await AsAsync(c, m => m.RequestAsync<GetChannelsRequest, GetChannelsResponse>(new GetChannelsRequest { SpaceId = 1, PageIndex = 1, PageSize = 50 }))).Data.Channels.Select(x => x.Id)).ShouldBe([w.One.Channel]);
        Ids((await AsAsync(c, m => m.RequestAsync<GetVariableSetsRequest, GetVariableSetsResponse>(new GetVariableSetsRequest { SpaceId = 1, PageIndex = 1, PageSize = 50 }))).Data.VariableSets.Select(x => x.Id)).ShouldNotContain(w.Two.VariableSet);
        Ids((await AsAsync(c, m => m.RequestAsync<GetReleasesRequest, GetReleasesResponse>(new GetReleasesRequest { SpaceId = 1, ProjectId = w.One.Project, PageIndex = 1, PageSize = 50 }))).Data.Releases.Select(x => x.Id)).ShouldBe([w.One.Release]);
        Ids((await AsAsync(c, m => m.RequestAsync<GetServerTaskListRequest, GetServerTaskListResponse>(new GetServerTaskListRequest { ProjectId = w.One.Project, PageIndex = 1, PageSize = 50 }))).Data.Items.Select(x => x.Id)).ShouldBe([w.One.Task]);
        (await AsAsync(c, m => m.RequestAsync<GetEventsRequest, GetEventsResponse>(new GetEventsRequest { SpaceId = 1, Take = 200 }))).Data.Events.ShouldAllBe(e => e.SpaceId == 1);
        (await AsAsync(c, m => m.RequestAsync<GetProjectSummariesRequest, GetProjectSummariesResponse>(new GetProjectSummariesRequest { SpaceId = 1 }))).Data.Groups.SelectMany(g => g.Projects).Select(p => p.Id).ShouldBe([w.One.Project]);
    }

    /// <summary>A resource stays in the space it was created in: an update naming another space (by a caller allowed in both) does not move it.</summary>
    [Fact]
    public async Task Updates_NamingAnotherSpace_DoNotMoveTheResource()
    {
        var w = await SeedAsync();

        await OutcomeAsync(Caller.BothSpaces, m => m.SendAsync<UpdateEnvironmentCommand, UpdateEnvironmentResponse>(new UpdateEnvironmentCommand { SpaceId = 1, Id = w.Two.Environment, Name = "renamed", Slug = "renamed" }));
        await OutcomeAsync(Caller.BothSpaces, m => m.SendAsync<UpdateProjectCommand, UpdateProjectResponse>(new UpdateProjectCommand { Id = w.Two.Project, Project = new CreateOrUpdateProjectModel { SpaceId = 1, Name = "renamed", Slug = "renamed", ProjectGroupId = w.Two.Group, LifecycleId = w.Two.Lifecycle, Json = "{}" } }));
        await OutcomeAsync(Caller.BothSpaces, m => m.SendAsync<UpdateVariableSetCommand, UpdateVariableSetResponse>(new UpdateVariableSetCommand { SpaceId = 1, Id = w.Two.VariableSet, Name = "renamed", OwnerType = VariableSetOwnerType.Project, OwnerId = w.Two.Project }));

        await Run<SquidDbContext>(async db =>
        {
            (await db.Set<DeploymentEnvironment>().AsNoTracking().SingleAsync(e => e.Id == w.Two.Environment)).ShouldSatisfyAllConditions(e => e.Name.ShouldBe("renamed"), e => e.SpaceId.ShouldBe(2));
            (await db.Set<Project>().AsNoTracking().SingleAsync(p => p.Id == w.Two.Project)).ShouldSatisfyAllConditions(p => p.Name.ShouldBe("renamed"), p => p.SpaceId.ShouldBe(2));
            (await db.Set<VariableSet>().AsNoTracking().SingleAsync(v => v.Id == w.Two.VariableSet)).ShouldSatisfyAllConditions(v => v.Name.ShouldBe("renamed"), v => v.SpaceId.ShouldBe(2));
        });
    }

    /// <summary>Environment names given to a registering agent resolve within the agent's space only, never to a same-named environment of another space.</summary>
    [Theory]
    [InlineData(1, "Environment 1,Environment 2", new[] { 1 })]
    [InlineData(2, "Environment 1,Environment 2", new[] { 2 })]
    public async Task EnvironmentNames_ResolveInTheRegisteringSpaceOnly(int spaceId, string names, int[] expectedSpaces)
    {
        var w = await SeedAsync();

        var found = await Run<IEnvironmentDataProvider, List<DeploymentEnvironment>>(environments => environments.GetEnvironmentsByNamesAsync(names.Split(',').ToList(), spaceId, CancellationToken.None));

        found.Select(e => e.Id).ShouldBe(expectedSpaces.Select(space => space == 1 ? w.One.Environment : w.Two.Environment));
    }

    private static int[] Ids(IEnumerable<int> ids) => ids.ToArray();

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
        catch (ProcessContextMismatchException)
        {
            return Outcome.BadRequest;
        }
        catch (Exception ex) when (!RaisedByAuthorization(ex))
        {
            // Authorized: the handler ran and failed on its own terms (not found, invalid state, ...).
            return Outcome.Authorized;
        }
    }

    private static bool RaisedByAuthorization(Exception ex) => ThrowSite(ex).Contains("Squid.Core.Services.Authorization", StringComparison.Ordinal) || ThrowSite(ex).Contains("Squid.Core.Middlewares.Authorization", StringComparison.Ordinal);

    private static string ThrowSite(Exception ex) => ex.StackTrace?.Split('\n').FirstOrDefault(line => line.TrimStart().StartsWith("at Squid.", StringComparison.Ordinal)) ?? string.Empty;

    private async Task<T> AsAsync<T>(Caller caller, Func<IMediator, Task<T>> send) => await Run<IMediator, T>(send, AsCaller(caller));

    private async Task<string> JsonOf<T>(Caller caller, Func<IMediator, Task<T>> send) => JsonSerializer.Serialize(await AsAsync(caller, send));

    private static Action<ContainerBuilder> AsCaller(Caller caller) => builder => builder.RegisterInstance<ICurrentUser>(caller == Caller.Internal ? new InternalUser() : new SpaceCaller(UserIdOf(caller))).SingleInstance();

    private static int UserIdOf(Caller caller) => 7200 + (int)caller;

    private sealed class SpaceCaller(int id) : ICurrentUser
    {
        public int? Id => id;
        public string Name => $"space-caller-{id}";
        public bool IsInternal => false;
    }

    // ── World ────────────────────────────────────────────────────────────────────────────────────

    private async Task<World> SeedAsync()
    {
        var one = await SeedSpaceAsync(1);
        var two = await SeedSpaceAsync(2);
        var world = new World(one, two);

        await GrantCallersAsync();

        return world;
    }

    // Built in space 1 by the shared builder, then every row of the set moved to the target space before anything reads it.
    private async Task<Space> SeedSpaceAsync(int spaceId)
    {
        Space space = null;

        await Run<IRepository, IUnitOfWork, SquidDbContext>(async (repository, unitOfWork, db) =>
        {
            var builder = new TestDataBuilder(repository, unitOfWork);
            var lifecycle = await builder.CreateLifecycleAsync($"Lifecycle {spaceId}");
            var group = await builder.CreateProjectGroupAsync($"Group {spaceId}");
            var environment = await builder.CreateEnvironmentAsync($"Environment {spaceId}");
            var project = await builder.CreateProjectAsync(0, 0, group.Id, lifecycle.Id, $"Project {spaceId}");
            var process = await AddAsync(db, new DeploymentProcess { ProjectId = project.Id, Version = 1, SpaceId = 1, LastModifiedDate = DateTimeOffset.UtcNow });
            var step = await builder.CreateDeploymentStepAsync(process.Id, 1, $"Step {spaceId}");
            var channel = await db.Set<Channel>().SingleAsync(c => c.ProjectId == project.Id);
            var release = await builder.CreateReleaseAsync(project.Id, channel.Id, $"{spaceId}.0.0");
            var task = await builder.CreateServerTaskAsync();
            var deployment = await builder.CreateDeploymentAsync(project.Id, environment.Id, release.Id, task.Id, channel.Id);
            var variableSet = await builder.CreateVariableSetAsync(VariableSetOwnerType.Project, project.Id);
            var machine = await builder.CreateMachineAsync(environment.Id, $"Machine {spaceId}");
            var interruption = await AddAsync(db, new DeploymentInterruption { ServerTaskId = task.Id, DeploymentId = deployment.Id, InterruptionType = InterruptionType.ManualIntervention, StepName = "Approve", ActionName = "Approve", SpaceId = 1 });

            task.ProjectId = project.Id;
            task.EnvironmentId = environment.Id;
            project.DeploymentProcessId = process.Id;

            foreach (var row in new object[] { lifecycle, group, environment, project, process, channel, release, task, deployment, variableSet, machine, interruption }) db.Entry(row).Property("SpaceId").CurrentValue = spaceId;

            await db.SaveChangesAsync();

            space = new Space(spaceId, group.Id, environment.Id, project.Id, process.Id, step.Id, channel.Id, release.Id, deployment.Id, task.Id, variableSet.Id, machine.Id, interruption.Id, lifecycle.Id);
        });

        return space;
    }

    private async Task GrantCallersAsync()
    {
        await Run<ITeamDataProvider, IUserRoleDataProvider, IScopedUserRoleDataProvider>(async (teams, roles, scopedRoles) =>
        {
            var everything = await RoleAsync(roles, "Everything but system administration", Enum.GetValues<Permission>().Where(p => p != Permission.AdministerSystem));
            var administrator = await RoleAsync(roles, "Administrator", BuiltInRoles.SystemAdministrator.Permissions);

            await GrantAsync(teams, scopedRoles, Caller.SpaceOne, everything, [1]);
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

    private static async Task<T> AddAsync<T>(SquidDbContext db, T entity) where T : class
    {
        db.Set<T>().Add(entity);
        await db.SaveChangesAsync();

        return entity;
    }
}
