using Squid.Core.Persistence.Entities.Apps;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Publishing.Recipes;
using Squid.Message.Models.Apps;
using Squid.Message.Models.Machines;
using EnvironmentEntity = Squid.Core.Persistence.Entities.Deployments.Environment;
using ProjectEntity = Squid.Core.Persistence.Entities.Deployments.Project;

namespace Squid.Core.Services.Publishing.Https;

/// <summary>Which https name each app has, and that its server knows it.</summary>
public interface IAppAddresses : IScopedDependency
{
    /// <summary>After an app was deployed: gives it a name when its server has https, and brings the server in line. An app on several servers gets none.</summary>
    Task DeployedAsync(ProjectEntity app, EnvironmentEntity environment, IReadOnlyList<Machine> servers, CancellationToken ct);

    /// <summary>After https of a server was turned on, or off: then <paramref name="domain"/> is null.</summary>
    Task ServerChangedAsync(Machine server, string domain, CancellationToken ct);
}

public sealed class AppAddresses(IServerHttpsStore https, IAppAddressStore store, IHttpsProxyOnServer proxy) : IAppAddresses
{
    public async Task DeployedAsync(ProjectEntity app, EnvironmentEntity environment, IReadOnlyList<Machine> servers, CancellationToken ct)
    {
        var known = await store.FindAsync(app.Id, environment.Id, ct).ConfigureAwait(false);
        var server = servers.Count == 1 ? servers[0] : null;
        var serverHttps = server == null ? null : await https.FindAsync(server.Id, ct).ConfigureAwait(false);

        // Moved, or on more servers than before: the name led to where it was.
        if (known != null && known.MachineId != server?.Id) await store.DropAsync(app.Id, environment.Id, ct).ConfigureAwait(false);

        if (serverHttps?.State != ServerHttpsStates.On) return;

        var address = IsStillRight(known, serverHttps) ? known : await GiveNameAsync(app, environment, serverHttps, ct).ConfigureAwait(false);

        await ApplyAsync(server, serverHttps.BaseDomain, address?.Host, ct).ConfigureAwait(false);
    }

    public async Task ServerChangedAsync(Machine server, string domain, CancellationToken ct)
    {
        await store.DropOnServerAsync(server.Id, domain, ct).ConfigureAwait(false);

        if (domain != null) await ApplyAsync(server, domain, null, ct).ConfigureAwait(false);
    }

    private static bool IsStillRight(AppAddress known, ServerHttps on) => known?.MachineId == on.MachineId && known.Host.EndsWith($".{on.BaseDomain}", StringComparison.Ordinal);

    private Task<AppAddress> GiveNameAsync(ProjectEntity app, EnvironmentEntity environment, ServerHttps on, CancellationToken ct)
    {
        var hosts = AppHostNames.For(app.Name, PublishedProjectMarker.TryParse(app.Json)?.PackageId, environment.Name, app.Id, environment.Id, on.BaseDomain);

        return store.GiveAsync(new AppAddress { MachineId = on.MachineId, ProjectId = app.Id, EnvironmentId = environment.Id }, hosts, ct);
    }

    private async Task ApplyAsync(Machine server, string domain, string waitFor, CancellationToken ct)
    {
        var apps = (await store.FindOnServerAsync(server.Id, ct).ConfigureAwait(false)).Select(a => AppOf(a.Address, a.PackageId)).ToList();
        var answer = await proxy.ApplyAppsAsync(server, new HttpsApps(domain, apps, waitFor), ct).ConfigureAwait(false);

        foreach (var app in apps)
            if (StateOf(app.Host, answer, waitFor) is { } state) await store.RecordAsync(server.Id, app.Host, state, ct).ConfigureAwait(false);
    }

    // The container is only ever this app's own: the one of its public part, by the name publishing gives it.
    private static HttpsApp AppOf(AppAddress address, string packageId) => new($"app-p{address.ProjectId}-e{address.EnvironmentId}", $"{ContainerAppPlan.ContainerNameBase(packageId)}-p{address.ProjectId}-e{address.EnvironmentId}", address.Host);

    // When the server said nothing of an app, only the one that was just deployed is known to be without its address: its container is a new one.
    private static HttpsAppState StateOf(string host, HttpsAppsAnswer answer, string waitFor)
    {
        if (answer.Apps.TryGetValue(host, out var said)) return said;

        return host == waitFor ? new HttpsAppState(AppHttpsStates.Failed, answer.Server.Code ?? ServerHttpsProblems.Unknown) : null;
    }
}
