using Squid.Core.Persistence.Entities.Apps;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Apps;
using Squid.Core.Services.Jobs;
using Squid.Core.Services.Publishing.Recipes;
using Squid.Message.Commands.Machine;
using Squid.Message.Models.Apps;
using Squid.Message.Models.Machines;
using EnvironmentEntity = Squid.Core.Persistence.Entities.Deployments.Environment;
using ProjectEntity = Squid.Core.Persistence.Entities.Deployments.Project;

namespace Squid.Core.Services.Publishing.Https;

/// <summary>Which https name each app has, and that its server knows it.</summary>
public interface IAppAddresses : IScopedDependency
{
    /// <summary>Before the containers of an app change. Whatever becomes of the deployment, its servers are told anew afterwards.</summary>
    Task DeployingAsync(DeployedApp app, CancellationToken ct);

    /// <summary>After an app was deployed: gives it a name when its server has https, and brings the server in line. An app on several servers gets none. After a deployment that failed the names stay as they are.</summary>
    Task DeployedAsync(DeployedApp app, bool succeeded, CancellationToken ct);

    /// <summary>After https of a server was turned on, or off: then <paramref name="domain"/> is null.</summary>
    Task ServerChangedAsync(Machine server, string domain, CancellationToken ct);

    /// <summary>Queues every server that is due.</summary>
    Task SweepAsync(CancellationToken ct);

    /// <summary>Tells one server, if it is still due.</summary>
    Task ApplyDueAsync(int machineId, CancellationToken ct);
}

/// <summary>An app, where it is deployed to, and the task that does it.</summary>
public sealed record DeployedApp(ProjectEntity App, EnvironmentEntity Environment, IReadOnlyList<Machine> Servers, int TaskId);

public sealed class AppAddresses(IServerHttpsStore https, IAppAddressStore store, IAppAddressSchedule schedule, IHttpsProxyOnServer proxy, IAppPlacementDataProvider machines, ISquidBackgroundJobClient jobs) : IAppAddresses
{
    private const int MostPerSweep = 50;

    public async Task DeployingAsync(DeployedApp app, CancellationToken ct)
    {
        var known = await store.FindAsync(app.App.Id, app.Environment.Id, ct).ConfigureAwait(false);

        // Its first name is given now, so that the server is told also when the deployment is stopped after the app came online.
        if (known == null && await HttpsOfAsync(app, ct).ConfigureAwait(false) is { } on) known = await GiveNameAsync(app, on, ct).ConfigureAwait(false);

        if (known != null) await schedule.ExpectChangeAsync([known.MachineId], ct).ConfigureAwait(false);
    }

    public async Task DeployedAsync(DeployedApp app, bool succeeded, CancellationToken ct)
    {
        var known = await store.FindAsync(app.App.Id, app.Environment.Id, ct).ConfigureAwait(false);
        var serverHttps = await HttpsOfAsync(app, ct).ConfigureAwait(false);

        if (succeeded) known = await RightNameAsync(app, known, serverHttps, ct).ConfigureAwait(false);

        if (serverHttps != null && known?.MachineId == serverHttps.MachineId) await ApplyAsync(app.Servers[0], serverHttps.BaseDomain, succeeded ? known.Host : null, app.TaskId, ct).ConfigureAwait(false);
    }

    public async Task ServerChangedAsync(Machine server, string domain, CancellationToken ct)
    {
        await store.DropOnServerAsync(server.Id, domain, ct).ConfigureAwait(false);

        if (domain != null) await ApplyAsync(server, domain, null, null, ct).ConfigureAwait(false);
    }

    public async Task SweepAsync(CancellationToken ct)
    {
        foreach (var machineId in await schedule.FindDueAsync(MostPerSweep, ct).ConfigureAwait(false))
            jobs.Enqueue<IMediator>(mediator => mediator.SendAsync<ApplyAppAddressesCommand, ApplyAppAddressesResponse>(new ApplyAppAddressesCommand { MachineId = machineId }, CancellationToken.None));
    }

    public async Task ApplyDueAsync(int machineId, CancellationToken ct)
    {
        var on = await https.FindAsync(machineId, ct).ConfigureAwait(false);

        if (on == null || await schedule.TakeAsync(machineId, onlyWhenDue: true, ct).ConfigureAwait(false) is not { } revision) return;

        var server = await machines.FindMachineAsync(on.SpaceId, machineId, ct).ConfigureAwait(false);

        // One that cannot be reached is not asked. Its apps are looked at again soon.
        if (server == null || AppServerRules.ProblemOf(server) != null) await schedule.EndAsync(machineId, revision, again: true, ct).ConfigureAwait(false);
        else await TellAsync(server, new HttpsApps(on.BaseDomain, revision, await AppsOnAsync(machineId, ct).ConfigureAwait(false), null), null, ct).ConfigureAwait(false);
    }

    // Null when the app is not on exactly one server, or that one has no https now.
    private async Task<ServerHttps> HttpsOfAsync(DeployedApp app, CancellationToken ct)
    {
        var found = app.Servers.Count == 1 ? await https.FindAsync(app.Servers[0].Id, ct).ConfigureAwait(false) : null;

        return found?.State == ServerHttpsStates.On ? found : null;
    }

    private async Task<AppAddress> RightNameAsync(DeployedApp app, AppAddress known, ServerHttps on, CancellationToken ct)
    {
        // Moved, or on more servers than before: the name led to where it was.
        if (known != null && (app.Servers.Count != 1 || known.MachineId != app.Servers[0].Id))
        {
            await store.DropAsync(app.App.Id, app.Environment.Id, ct).ConfigureAwait(false);
            await schedule.ExpectChangeAsync([known.MachineId], ct).ConfigureAwait(false);
            known = null;
        }

        if (on == null || known?.Host.EndsWith($".{on.BaseDomain}", StringComparison.Ordinal) == true) return known;

        return await GiveNameAsync(app, on, ct).ConfigureAwait(false);
    }

    private Task<AppAddress> GiveNameAsync(DeployedApp app, ServerHttps on, CancellationToken ct)
    {
        var packageId = PublishedProjectMarker.TryParse(app.App.Json)?.PackageId;
        var hosts = AppHostNames.For(app.App.Name, packageId, app.Environment.Name, app.App.Id, app.Environment.Id, on.BaseDomain);
        var container = $"{ContainerAppPlan.ContainerNameBase(packageId)}-p{app.App.Id}-e{app.Environment.Id}";

        return store.GiveAsync(new AppAddress { MachineId = on.MachineId, ProjectId = app.App.Id, EnvironmentId = app.Environment.Id, Container = container }, hosts, ct);
    }

    private async Task ApplyAsync(Machine server, string domain, string waitFor, int? taskId, CancellationToken ct)
    {
        if (await schedule.TakeAsync(server.Id, onlyWhenDue: false, ct).ConfigureAwait(false) is not { } revision) return;

        await TellAsync(server, new HttpsApps(domain, revision, await AppsOnAsync(server.Id, ct).ConfigureAwait(false), waitFor), taskId, ct).ConfigureAwait(false);
    }

    private async Task TellAsync(Machine server, HttpsApps apps, int? taskId, CancellationToken ct)
    {
        // Asked before: one that ends meanwhile may have changed the containers after they were looked at.
        var isDeploying = await schedule.IsDeployingAsync(server.Id, taskId, ct).ConfigureAwait(false);
        var answer = await proxy.ApplyAppsAsync(server, apps, ct).ConfigureAwait(false);
        var states = apps.Apps.Select(a => (a.Host, State: StateOf(a.Host, answer, apps.WaitFor))).Where(s => s.State != null).ToList();

        foreach (var (host, state) in states) await store.RecordAsync(server.Id, host, state, ct).ConfigureAwait(false);

        var again = isDeploying || answer.Server.State == ServerHttpsStates.Failed || states.Any(s => s.State.State == AppHttpsStates.Waiting);

        await https.RecordLookAsync(server.Id, apps.Revision, answer.Server, ct).ConfigureAwait(false);
        await schedule.EndAsync(server.Id, apps.Revision, again, ct).ConfigureAwait(false);
    }

    private async Task<List<HttpsApp>> AppsOnAsync(int machineId, CancellationToken ct) => (await store.FindOnServerAsync(machineId, ct).ConfigureAwait(false)).Select(a => new HttpsApp($"app-p{a.ProjectId}-e{a.EnvironmentId}", a.Container, a.Host)).ToList();

    // When the server failed and said nothing of an app, only the one that was just deployed is known to be without its address: its container is a new one. Without its web server all of them are.
    private static HttpsAppState StateOf(string host, HttpsAppsAnswer answer, string waitFor)
    {
        if (answer.Apps.TryGetValue(host, out var said)) return said;

        return answer.Server.State == ServerHttpsStates.Failed && (host == waitFor || ServerHttpsProblems.OfTheWebServer.Contains(answer.Server.Code ?? string.Empty)) ? new HttpsAppState(AppHttpsStates.Failed, answer.Server.Code ?? ServerHttpsProblems.Unknown) : null;
    }
}
