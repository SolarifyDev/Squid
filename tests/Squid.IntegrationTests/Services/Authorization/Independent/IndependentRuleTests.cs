using System.Collections.Concurrent;
using System.Globalization;
using Mediator.Net.Context;
using Mediator.Net.Contracts;
using Microsoft.EntityFrameworkCore;
using Moq;
using Squid.Core.Middlewares.Authorization;
using Squid.Core.Persistence.Db;
using Squid.Core.Services.Authorization;
using Squid.Core.Services.Authorization.Exceptions;
using Squid.Core.Services.Authorization.Scopes;
using Squid.Core.Services.Identity;
using Squid.Message.Requests;
using Squid.Message.Requests.Deployments.Channel;
using Squid.Message.Requests.Deployments.Deployment;
using Squid.Message.Requests.Deployments.Environment;
using Squid.Message.Requests.Deployments.Process;
using Squid.Message.Requests.Deployments.Project;
using Squid.Message.Requests.Deployments.ProjectGroup;
using Squid.Message.Requests.Deployments.Release;
using Squid.Message.Requests.Deployments.ServerTask;
using Squid.Message.Requests.Deployments.Variable;
using Squid.Message.Requests.Events;
using Squid.Message.Requests.Machines;
using Squid.Message.Response;

namespace Squid.IntegrationTests.Services.Authorization.Independent;

/// <summary>
/// Squid's own answers compared with <see cref="PlainRule"/> over random worlds on real Postgres. Every single thing is asked for by its id
/// through the authorization step, and every list is read through the whole pipeline, so a list and a check that disagree show up here.
/// A failure names its seed; add that seed to <see cref="Seeds"/>.
/// </summary>
public class IndependentRuleTests : IntegrationTestBase<IndependentRuleTests>
{
    private const int WorldsPerSeed = 100, Workers = 6, ShownDifferences = 25;

    public IndependentRuleTests() : base("IndependentRule", "squid_it_independent_rule")
    {
    }

    public static TheoryData<int> Seeds => new(1, 2, 3, 20261222);

    private static readonly Dictionary<Kind, (string Permission, Func<Thing, IMessage> Open)> Opening = new()
    {
        [Kind.Project] = ("ProjectView", t => new GetProjectRequest { SpaceId = t.Space, Id = t.Id }),
        [Kind.ProjectGroup] = ("ProjectView", t => new GetProjectGroupRequest { SpaceId = t.Space, Id = t.Id }),
        [Kind.Environment] = ("EnvironmentView", t => new GetEnvironmentRequest { SpaceId = t.Space, Id = t.Id }),
        [Kind.Machine] = ("MachineView", t => new GetMachineRequest { SpaceId = t.Space, Id = t.Id }),
        [Kind.Channel] = ("ChannelView", t => new GetChannelRequest { SpaceId = t.Space, Id = t.Id }),
        [Kind.VariableSet] = ("VariableView", t => new GetVariableSetRequest { SpaceId = t.Space, Id = t.Id }),
        [Kind.Process] = ("ProcessView", t => new GetDeploymentProcessRequest { SpaceId = t.Space, Id = t.Id }),
        [Kind.Release] = ("ReleaseView", t => new GetReleaseDetailRequest { SpaceId = t.Space, ReleaseId = t.Id }),
        [Kind.Deployment] = ("DeploymentView", t => new GetDeploymentRequest { SpaceId = t.Space, Id = t.Id }),
        [Kind.Task] = ("TaskView", t => new GetServerTaskRequest { TaskId = t.Id })
    };

    /// <summary>Worlds nobody has looked at yet, other ones every day.</summary>
    public static TheoryData<int> SeedsOfToday => new(Enumerable.Range(0, 30).Select(i => int.Parse(DateTime.UtcNow.ToString("yyMMdd", CultureInfo.InvariantCulture)) * 100 + i));

    [Theory]
    [MemberData(nameof(Seeds))]
    public Task SquidAnswersAsTheRuleSays(int seed) => CompareWorldsAsync(seed);

    [Theory]
    [Trait("Category", "AccessLongRun")]
    [MemberData(nameof(SeedsOfToday))]
    public Task SquidAnswersAsTheRuleSays_InWorldsOfToday(int seed) => CompareWorldsAsync(seed);

    private async Task CompareWorldsAsync(int seed)
    {
        var worlds = RandomWorlds.Make(seed, WorldsPerSeed);
        var differences = new ConcurrentBag<string>();

        await Run<SquidDbContext>(db => db.Database.ExecuteSqlRawAsync(RandomWorlds.Sql(worlds).Replace("{", "{{").Replace("}", "}}")));

        await Parallel.ForEachAsync(worlds.SelectMany(world => world.People.Select(person => (world, person))), new ParallelOptions { MaxDegreeOfParallelism = Workers }, async (pair, ct) =>
        {
            foreach (var difference in await CompareAsync(pair.world, pair.person, ct)) differences.Add($"seed {seed}, space {pair.world.Space}, {pair.person.Name} ({pair.person.Id}): {difference}");
        });

        differences.ShouldBeEmpty($"{differences.Count} answers differ from the rule:\n{string.Join("\n", differences.OrderBy(d => d, StringComparer.Ordinal).Take(ShownDifferences))}");
    }

    private async Task<List<string>> CompareAsync(World world, Person person, CancellationToken ct)
    {
        await using var scope = CurrentScope.BeginLifetimeScope(builder => builder.RegisterInstance(new Caller(person.Id)).As<ICurrentUser>().SingleInstance());

        List<string> differences = [.. await CompareOpeningAsync(scope, world, person, ct), .. await CompareListsAsync(scope.Resolve<IMediator>(), world, person, ct)];

        return differences;
    }

    // ── One thing at a time ─────────────────────────────────────────────────────────────────────

    private static async Task<List<string>> CompareOpeningAsync(ILifetimeScope scope, World world, Person person, CancellationToken ct)
    {
        var step = new AuthorizationSpecification<IContext<IMessage>>(scope.Resolve<IAuthorizationService>(), scope.Resolve<ICurrentUser>(), scope.Resolve<IMessageScopeTargetResolver>(), scope.Resolve<IResourceScopeContext>());
        var differences = new List<string>();

        foreach (var thing in world.Things)
        {
            var may = PlainRule.May(person, Opening[thing.Kind].Permission, thing);
            var did = await IsAllowedAsync(step, Opening[thing.Kind].Open(thing), ct);

            if (may != did) differences.Add($"opening {thing.Kind} {thing.Id}: rule {may}, Squid {did}");
        }

        return differences;
    }

    private static async Task<bool> IsAllowedAsync(AuthorizationSpecification<IContext<IMessage>> step, IMessage message, CancellationToken ct)
    {
        var context = new Mock<IContext<IMessage>>();
        context.Setup(c => c.Message).Returns(message);

        try
        {
            await step.BeforeExecute(context.Object, ct);
            await step.AfterExecute(context.Object, ct);

            return true;
        }
        catch (Exception ex) when (ex is PermissionDeniedException or ResourceInUngrantedSpaceException)
        {
            return false;
        }
    }

    // ── Lists ───────────────────────────────────────────────────────────────────────────────────

    private static async Task<List<string>> CompareListsAsync(IMediator mediator, World world, Person person, CancellationToken ct)
    {
        var space = world.Space;
        var all = PagedRequest.MaxTake;
        var differences = new List<string>();

        await CompareAsync("projects", Kind.Project, _ => true, async () => Ids((await mediator.RequestAsync<ListProjectsRequest, ListProjectsResponse>(new ListProjectsRequest { SpaceId = space, Take = all }, ct)).Data, p => p.Id));
        await CompareAsync("project groups", Kind.ProjectGroup, _ => true, async () => Ids((await mediator.RequestAsync<ListProjectGroupsRequest, ListProjectGroupsResponse>(new ListProjectGroupsRequest { SpaceId = space, Take = all }, ct)).Data, g => g.Id));
        await CompareAsync("environments", Kind.Environment, _ => true, async () => Ids((await mediator.RequestAsync<ListEnvironmentsRequest, ListEnvironmentsResponse>(new ListEnvironmentsRequest { SpaceId = space, Take = all }, ct)).Data, e => e.Id));
        await CompareAsync("machines", Kind.Machine, _ => true, async () => Ids((await mediator.RequestAsync<ListMachinesRequest, ListMachinesResponse>(new ListMachinesRequest { SpaceId = space, Take = all }, ct)).Data, m => m.Id));
        await CompareAsync("channels", Kind.Channel, _ => true, async () => Ids((await mediator.RequestAsync<ListChannelsRequest, ListChannelsResponse>(new ListChannelsRequest { SpaceId = space, Take = all }, ct)).Data, c => c.Id));
        await CompareAsync("variable sets", Kind.VariableSet, _ => true, async () => Ids((await mediator.RequestAsync<ListVariableSetsRequest, ListVariableSetsResponse>(new ListVariableSetsRequest { SpaceId = space, Take = all }, ct)).Data, v => v.Id));
        await CompareAsync("processes", Kind.Process, _ => true, async () => Ids((await mediator.RequestAsync<ListDeploymentProcessesRequest, ListDeploymentProcessesResponse>(new ListDeploymentProcessesRequest { SpaceId = space, Take = all }, ct)).Data, p => p.Id));
        await CompareWithAsync("events", Kind.Deployment, "ProjectView", _ => true, async () => Ids((await mediator.RequestAsync<ListEventsRequest, ListEventsResponse>(new ListEventsRequest { SpaceId = space, Take = all }, ct)).Data, e => (int)e.Id));

        foreach (var project in world.Things.Where(thing => thing.Kind == Kind.Project))
        {
            await CompareAsync($"releases of {project.Id}", Kind.Release, thing => thing.Project == project.Id, async () => Ids((await mediator.RequestAsync<ListReleasesRequest, ListReleasesResponse>(new ListReleasesRequest { SpaceId = space, ProjectId = project.Id, Take = all }, ct)).Data, r => r.Id), project);
            await CompareAsync($"tasks of {project.Id}", Kind.Task, thing => thing.Project == project.Id, async () => Ids((await mediator.RequestAsync<ListServerTasksRequest, ListServerTasksResponse>(new ListServerTasksRequest { ProjectId = project.Id, Take = all }, ct)).Data, t => t.Id), project);
        }

        return differences;

        Task CompareAsync(string name, Kind kind, Func<Thing, bool> asked, Func<Task<(List<int>, int)>> read, Thing about = null) => CompareWithAsync(name, kind, Opening[kind].Permission, asked, read, about);

        async Task CompareWithAsync(string name, Kind kind, string permission, Func<Thing, bool> asked, Func<Task<(List<int> Ids, int Total)>> read, Thing about = null)
        {
            var mayAsk = about == null ? PlainRule.HoldsInSpace(person, permission, space) : PlainRule.May(person, permission, about);
            var expected = mayAsk ? Text(world.Things.Where(thing => thing.Kind == kind && asked(thing) && PlainRule.Lists(person, permission, thing, world)).Select(thing => thing.Id)) : "refused";
            var shown = await ShownAsync(read);

            if (expected != shown) differences.Add($"list of {name}: rule {expected}, Squid {shown}");
        }
    }

    private static async Task<string> ShownAsync(Func<Task<(List<int> Ids, int Total)>> read)
    {
        try
        {
            var (ids, total) = await read();

            return total == ids.Count ? Text(ids) : $"{Text(ids)} but counts {total}";
        }
        catch (Exception ex) when (ex is PermissionDeniedException or ResourceInUngrantedSpaceException)
        {
            return "refused";
        }
    }

    private static (List<int>, int) Ids<T>(PagedResult<T> page, Func<T, int> id) => (page.Items.Select(id).ToList(), page.TotalCount);

    private static string Text(IEnumerable<int> ids) => $"[{string.Join(",", ids.Order())}]";

    private sealed record Caller(int? Id) : ICurrentUser
    {
        public string Name => $"u{Id}";
        public bool IsInternal => false;
    }
}
