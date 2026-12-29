using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Apps;
using Squid.Core.Services.DeploymentExecution.Exceptions;
using Squid.Core.Services.Events;
using Squid.Core.Services.Identity;
using Squid.Core.Services.Jobs;
using Squid.Core.Settings.Publishing;
using Squid.Message.Commands.Machine;
using Squid.Message.Enums.Events;
using Squid.Message.Models.Events;
using Squid.Message.Models.Machines;

namespace Squid.Core.Services.Publishing.Https;

/// <summary>Whether the apps of a server get https. A person asks; a background job does it on the server; the row says how it went.</summary>
public interface IServerHttpsService : IScopedDependency
{
    Task<ServerHttpsDto> GetAsync(int spaceId, int machineId, CancellationToken ct);

    Task<ServerHttpsDto> TurnOnAsync(TurnOnServerHttpsCommand command, CancellationToken ct);

    Task<ServerHttpsDto> TurnOffAsync(TurnOffServerHttpsCommand command, CancellationToken ct);

    Task ApplyAsync(ApplyServerHttpsCommand command, CancellationToken ct);
}

public sealed class ServerHttpsService(IAppPlacementDataProvider machines, IServerHttpsStore store, IHttpsProxyOnServer servers, IAppAddresses addresses, IAppAddressStore names, ISquidBackgroundJobClient jobs, IEventService events, ICurrentUser currentUser, HttpsProxySetting setting, TimeProvider time = null) : IServerHttpsService
{
    /// <summary>What a person agrees to. Said by the refusal too, so nobody agrees without having read it.</summary>
    public const string Terms = "Ports 80 and 443 of the server are opened to everybody; Docker opens them also where ufw closes them. Every app's name is listed in public certificate logs for good, and with a name made from the IP address the server's address too. Such a name depends on sslip.io, a service of somebody else. The certificates come from Let's Encrypt, whose terms at letsencrypt.org/repository then hold for you.";

    // What only comes after the web server of before was removed. After any other failure it may still run, with the names of the apps.
    private static readonly HashSet<string> SurelyOff = [ServerHttpsProblems.PortTaken, ServerHttpsProblems.NameNotFound, ServerHttpsProblems.NotReachable, ServerHttpsProblems.NotAllowedByDomain, ServerHttpsProblems.LimitReached, ServerHttpsProblems.NoCertificate];

    private DateTimeOffset Now => (time ?? TimeProvider.System).GetUtcNow();

    public async Task<ServerHttpsDto> GetAsync(int spaceId, int machineId, CancellationToken ct) => await DescribeAsync(await FindMachineAsync(spaceId, machineId, ct).ConfigureAwait(false), ct).ConfigureAwait(false);

    public async Task<ServerHttpsDto> TurnOnAsync(TurnOnServerHttpsCommand command, CancellationToken ct)
    {
        var machine = await FindMachineAsync(command.SpaceId.GetValueOrDefault(), command.MachineId, ct).ConfigureAwait(false);
        var domain = HttpsDomains.Read(command.BaseDomain, command.PublicIp);

        EnsureUsable(machine);
        EnsureAccepted(command);
        EnsureSameDomain(await store.FindAsync(machine.Id, ct).ConfigureAwait(false), domain);

        return await BeginAsync(machine, domain, ServerHttpsStates.Starting, ct).ConfigureAwait(false);
    }

    public async Task<ServerHttpsDto> TurnOffAsync(TurnOffServerHttpsCommand command, CancellationToken ct)
    {
        var machine = await FindMachineAsync(command.SpaceId.GetValueOrDefault(), command.MachineId, ct).ConfigureAwait(false);
        var known = await store.FindAsync(machine.Id, ct).ConfigureAwait(false);

        if (known == null) return await DescribeAsync(machine, ct).ConfigureAwait(false);

        return await BeginAsync(machine, known.BaseDomain, ServerHttpsStates.Stopping, ct).ConfigureAwait(false);
    }

    public async Task ApplyAsync(ApplyServerHttpsCommand command, CancellationToken ct)
    {
        var https = await store.FindAsync(command.MachineId, ct).ConfigureAwait(false);

        if (https == null || https.Attempt != command.Attempt || !ServerHttpsStore.Working.Contains(https.State)) return;

        if (IsTooLate(https))
        {
            await store.EndAsync(https.MachineId, https.Attempt, new HttpsProxyAnswer(ServerHttpsStates.Failed, ServerHttpsProblems.Interrupted), ct).ConfigureAwait(false);
            return;
        }

        var machine = await FindMachineAsync(https.SpaceId, https.MachineId, ct).ConfigureAwait(false);
        var answer = https.State == ServerHttpsStates.Starting ? await servers.TurnOnAsync(machine, https.BaseDomain, ct).ConfigureAwait(false) : await servers.TurnOffAsync(machine, ct).ConfigureAwait(false);

        var isLast = await store.EndAsync(https.MachineId, https.Attempt, answer, ct).ConfigureAwait(false);

        if (isLast && answer.State != ServerHttpsStates.Failed) await addresses.ServerChangedAsync(machine, answer.State == ServerHttpsStates.On ? https.BaseDomain : null, ct).ConfigureAwait(false);
    }

    private async Task<ServerHttpsDto> BeginAsync(Machine machine, string domain, string state, CancellationToken ct)
    {
        var wanted = new ServerHttps { SpaceId = machine.SpaceId, MachineId = machine.Id, BaseDomain = domain, State = state, ChangedBy = currentUser.Id ?? 0, ChangedDate = Now };
        var attempt = await store.BeginAsync(wanted, ct).ConfigureAwait(false) ?? throw new ServerHttpsRefusedException("the server is still working on the last change. Wait until it is done.");

        await events.RecordAsync(ChangedEvent(machine, domain, state), ct).ConfigureAwait(false);
        await QueueAsync(machine.Id, attempt, ct).ConfigureAwait(false);

        return await DescribeAsync(machine, ct).ConfigureAwait(false);
    }

    private async Task QueueAsync(int machineId, int attempt, CancellationToken ct)
    {
        try
        {
            jobs.Enqueue<IMediator>(mediator => mediator.SendAsync<ApplyServerHttpsCommand, ApplyServerHttpsResponse>(new ApplyServerHttpsCommand { MachineId = machineId, Attempt = attempt }, CancellationToken.None));
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Https of server {MachineId} could not be queued", machineId);

            await store.EndAsync(machineId, attempt, new HttpsProxyAnswer(ServerHttpsStates.Failed, ServerHttpsProblems.Interrupted), ct).ConfigureAwait(false);
        }
    }

    private async Task<Machine> FindMachineAsync(int spaceId, int machineId, CancellationToken ct) => await machines.FindMachineAsync(spaceId, machineId, ct).ConfigureAwait(false) ?? throw new DeploymentEntityNotFoundException("Machine", machineId);

    private static void EnsureUsable(Machine machine)
    {
        if (AppServerRules.ProblemOf(machine) is { } problem)
            throw new ServerHttpsRefusedException($"{machine.Name} cannot give apps an address now. {problem}");
    }

    private static void EnsureAccepted(TurnOnServerHttpsCommand command)
    {
        if (!command.Accepted) throw new ServerHttpsRefusedException($"agree to this first. {Terms}");
    }

    // The apps have their names under the domain they were given.
    private static void EnsureSameDomain(ServerHttps known, string domain)
    {
        if (known != null && known.BaseDomain != domain && !SurelyOff.Contains(known.ResultCode ?? string.Empty))
            throw new ServerHttpsRefusedException($"the apps have names under {known.BaseDomain}. Give back the ports first to use another domain.");
    }

    // The script could still run when a person may ask again.
    private bool IsTooLate(ServerHttps https) => Now - https.ChangedDate > setting.LostAfter - setting.Patience;

    private bool IsLost(ServerHttps https) => ServerHttpsStore.Working.Contains(https.State) && https.ChangedDate < Now - setting.LostAfter;

    // While it is on, what the last look found counts first, and then what did not work when a person asked for a newer web server.
    private (string State, string Code, string Detail) NowOf(ServerHttps https)
    {
        if (IsLost(https)) return (ServerHttpsStates.Failed, ServerHttpsProblems.Interrupted, https.ResultDetail);

        return https.State == ServerHttpsStates.On && https.WebServerCode != null ? (https.State, https.WebServerCode, https.WebServerDetail) : (https.State, https.ResultCode, https.ResultDetail);
    }

    private async Task<ServerHttpsDto> DescribeAsync(Machine machine, CancellationToken ct)
    {
        var https = await store.FindAsync(machine.Id, ct).ConfigureAwait(false);
        var refusal = AppServerRules.ProblemOf(machine);

        if (https == null) return new ServerHttpsDto { State = ServerHttpsStates.Off, Refusal = refusal };

        var (state, code, detail) = NowOf(https);

        var apps = await names.FindOnServerAsync(machine.Id, ct).ConfigureAwait(false);

        return new ServerHttpsDto { State = state, Names = apps.Select(a => a.Host).Order(StringComparer.Ordinal).ToList(), BaseDomain = https.BaseDomain, Code = code, Message = ServerHttpsWords.Of(code, detail, https.BaseDomain), ChangedDate = https.ChangedDate, CheckedDate = https.CheckedDate, HasNewerWebServer = state == ServerHttpsStates.On && https.WebServerImage != null && https.WebServerImage != setting.Image, Refusal = refusal };
    }

    private static RecordEventRequest ChangedEvent(Machine machine, string domain, string state) => new()
    {
        Category = EventCategory.DocumentModified,
        SpaceId = machine.SpaceId,
        MachineId = machine.Id,
        DocumentId = machine.Id,
        References = new DocumentEventReferences
        {
            DocumentType = "Machine",
            Name = machine.Name,
            DocumentId = machine.Id,
            Changes = [new DocumentFieldChange { Field = "Https", NewValue = state == ServerHttpsStates.Starting ? $"turned on for *.{domain}" : $"turned off for *.{domain}" }]
        }
    };
}
