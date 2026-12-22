using Microsoft.AspNetCore.Http;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Account.ApiKeys;
using Squid.Core.Services.Deployments.Environments;
using Squid.Core.Services.Events;
using Squid.Core.Services.Machines.Exceptions;
using Squid.Message.Commands.Machine;
using Squid.Message.Contracts;
using Squid.Message.Enums.Events;
using Squid.Message.Models.Events;
using Squid.Message.Models.Machines;
using Squid.Message.Response;

namespace Squid.Core.Services.Machines.Enrollment;

/// <summary>Set on the request by the enrollment ticket's authentication: the ticket the call presented, which then restricts everything the call does.</summary>
public interface ITargetEnrollmentTicketFeature
{
    TargetEnrollmentTicketCaller Caller { get; }
}

public sealed record TargetEnrollmentTicketFeature(TargetEnrollmentTicketCaller Caller) : ITargetEnrollmentTicketFeature;

/// <summary>
/// What a call that presents a target enrollment ticket may do, for one request scope. Nothing changes for a call without a ticket. With one, the
/// submitted message must be the registration of the ticket's kind, in its space, with its name, subscription id and listening host when it binds
/// them, and no machine policy (<see cref="BeginAsync"/>). A revoked ticket is refused. Its first use must also name exactly the bound
/// environments and roles, come before the ticket expires while its issuer's key can still call, and enroll a new target. Afterwards only the
/// target it enrolled may present it again, as agents do on every start (<see cref="EnsureRegistersOwnMachine"/>, called by the registration
/// as it finds the existing target): that keeps the target's environments and roles (<see cref="KeepsPlacement"/>) and its certificate, unless
/// the agent renews its certificate on every start (a Kubernetes agent), which is audited. A first use that registers records the target with
/// the ticket for good and the audit event; one that fails gives the ticket back.
/// </summary>
public interface ITargetEnrollmentGate : IScopedDependency
{
    /// <summary>Whether the registration must leave the existing target's environments and roles as they are: its ticket's target registering again.</summary>
    bool KeepsPlacement { get; }

    Task BeginAsync(object message, CancellationToken ct);

    /// <summary>Refuses a ticketed registration that would update another target than the one its ticket enrolled (or change its kept certificate), or a first use that would update any.</summary>
    void EnsureRegistersOwnMachine(Machine existing);

    Task CompleteAsync(object result, CancellationToken ct);

    Task AbandonAsync();
}

// The HTTP context is optional: the pipe resolves this gate in every host, and a host without HTTP (a pipeline container, a job) has no ticket.
public sealed class TargetEnrollmentGate(ITargetEnrollmentTicketUses uses, IIssuingApiKeyCheck issuingKey, IEnvironmentDataProvider environments, IEventService events, IUnitOfWork unitOfWork, IHttpContextAccessor httpContext = null, TimeProvider time = null) : ITargetEnrollmentGate
{
    private TargetEnrollmentTicketPayload _ticket;

    private IEnrollableRegistration _registration;

    private bool _begun;

    private bool _firstUse;

    private int? _enrolledMachineId;

    private string _previousThumbprint;

    private TargetEnrollmentTicketPayload Presented => httpContext?.HttpContext?.Features.Get<ITargetEnrollmentTicketFeature>()?.Caller?.Ticket;

    public bool KeepsPlacement => _begun && !_firstUse && Presented != null;

    public async Task BeginAsync(object message, CancellationToken ct)
    {
        if ((_ticket = Presented) == null) return;

        _registration = message as IEnrollableRegistration ?? throw new TargetEnrollmentOutsideTicketException("operation");

        EnsureWithinTicket();

        await TakeOrRecognizeAsync(ct).ConfigureAwait(false);

        _begun = true;
    }

    public void EnsureRegistersOwnMachine(Machine existing)
    {
        if (Presented == null) return;

        if (!_begun)
            throw new TargetEnrollmentOutsideTicketException("operation");

        if (_firstUse && existing != null)
            throw new TargetEnrollmentOutsideTicketException("target (it already exists; a ticket enrolls a new one)");

        if (_firstUse) return;

        if (existing?.Id != _enrolledMachineId)
            throw new TargetEnrollmentTicketUsedException();

        EnsureKeptCertificate(existing);
    }

    public async Task CompleteAsync(object result, CancellationToken ct)
    {
        if (!_firstUse)
        {
            await RecordRenewedCertificateAsync(ct).ConfigureAwait(false);
            return;
        }

        if (result is not SquidResponse<RegisterMachineResponseData> { Data.MachineId: > 0 } registered)
        {
            await AbandonAsync().ConfigureAwait(false);
            return;
        }

        await uses.CompleteAsync(_ticket, registered.Data.MachineId, ct).ConfigureAwait(false);
        await RecordAsync(EventCategory.TargetEnrolled, registered.Data.MachineId, TargetEnrollmentEvents.References(_ticket, registered.Data.MachineId), ct).ConfigureAwait(false);

        _firstUse = false;
    }

    public async Task AbandonAsync()
    {
        if (!_firstUse) return;

        _firstUse = false;

        await uses.ReleaseAsync(_ticket, CancellationToken.None).ConfigureAwait(false);
    }

    // ── What the ticket binds ───────────────────────────────────────────────

    private void EnsureWithinTicket()
    {
        Ensure(_registration.Style == _ticket.Kind, "kind");
        Ensure(_registration.SpaceId == _ticket.SpaceId, "space");
        Ensure(_registration.MachinePolicyId == null, "machine policy");
        Ensure(_ticket.MachineName == null || string.Equals(_registration.MachineName, _ticket.MachineName, StringComparison.Ordinal), "name");
        Ensure(_ticket.SubscriptionId == null || string.Equals(_registration.SubscriptionId, _ticket.SubscriptionId, StringComparison.Ordinal), "subscription id");
        Ensure(_ticket.ListeningHostName == null || string.Equals(HostOf(_registration.Uri), _ticket.ListeningHostName, StringComparison.OrdinalIgnoreCase), "listening host");
    }

    // Only a first use names its placement: the target registering again keeps the one it has, whatever became of the environments' names since.
    private async Task EnsurePlacementWithinTicketAsync(CancellationToken ct)
    {
        Ensure(Csv(_registration.Roles).SetEquals(_ticket.Roles), "roles");
        Ensure(await NamesTheBoundEnvironmentsAsync(_registration.Environments, ct).ConfigureAwait(false), "environments");
    }

    private async Task<bool> NamesTheBoundEnvironmentsAsync(string environmentNames, CancellationToken ct)
    {
        var names = Csv(environmentNames).ToList();
        var found = names.Count == 0 ? [] : await environments.GetEnvironmentsByNamesAsync(names, _ticket.SpaceId, ct).ConfigureAwait(false);

        return found.Count == names.Count && found.Select(e => e.Id).ToHashSet().SetEquals(_ticket.EnvironmentIds);
    }

    private static string HostOf(string uri) => System.Uri.TryCreate(uri, UriKind.Absolute, out var parsed) ? parsed.Host : null;

    private static HashSet<string> Csv(string values) => (values ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToHashSet(StringComparer.OrdinalIgnoreCase);

    private static void Ensure(bool within, string field)
    {
        if (!within)
            throw new TargetEnrollmentOutsideTicketException(field);
    }

    // ── Once ────────────────────────────────────────────────────────────────

    // A ticket no registration holds is a first use; a revoked one is nothing any more; a taken one is only its own target again.
    private async Task TakeOrRecognizeAsync(CancellationToken ct)
    {
        var use = await uses.FindAsync(_ticket.Id, ct).ConfigureAwait(false);

        if (use?.RevokedAt is { } revokedAt)
            throw new TargetEnrollmentTicketRevokedException(revokedAt);

        if (use != null)
        {
            _enrolledMachineId = use.MachineId ?? throw new TargetEnrollmentTicketUsedException();
            return;
        }

        await TakeFirstUseAsync(ct).ConfigureAwait(false);
    }

    private async Task TakeFirstUseAsync(CancellationToken ct)
    {
        await EnsurePlacementWithinTicketAsync(ct).ConfigureAwait(false);

        if (TargetEnrollmentTicketCodec.IsExpired(_ticket, (time ?? TimeProvider.System).GetUtcNow()))
            throw new TargetEnrollmentTicketExpiredException(DateTimeOffset.FromUnixTimeSeconds(_ticket.ExpiresAt));

        if (!await issuingKey.IsStillValidAsync(_ticket.UserId, _ticket.ApiKeyId, ct).ConfigureAwait(false))
            throw new TargetEnrollmentTicketInvalidException();

        if (!await uses.TryTakeAsync(_ticket, ct).ConfigureAwait(false))
            throw new TargetEnrollmentTicketUsedException();

        _firstUse = true;
    }

    // ── Its certificate ─────────────────────────────────────────────────────

    private void EnsureKeptCertificate(Machine existing)
    {
        var stored = EndpointJsonHelper.GetField(existing.Endpoint, "Thumbprint");

        if (string.Equals(stored, _registration.Thumbprint, StringComparison.OrdinalIgnoreCase)) return;

        if (!_registration.RenewsCertificateOnStart)
            throw new TargetEnrollmentOutsideTicketException("certificate thumbprint (the agent keeps its certificate when it registers again; enroll a new target with a new ticket)");

        _previousThumbprint = stored ?? string.Empty;
    }

    private async Task RecordRenewedCertificateAsync(CancellationToken ct)
    {
        if (_previousThumbprint == null || _enrolledMachineId is not { } machineId) return;

        var (previous, current) = (TargetEnrollmentEvents.Fingerprint(_previousThumbprint), TargetEnrollmentEvents.Fingerprint(_registration.Thumbprint));

        Log.Warning("Machine {MachineId} registered again with enrollment ticket {TicketId} and a new certificate: {PreviousThumbprint} -> {Thumbprint}", machineId, _ticket.Id, previous, current);

        await RecordAsync(EventCategory.TargetReEnrolled, machineId, TargetEnrollmentEvents.References(_ticket, machineId) with { PreviousThumbprint = previous, Thumbprint = current }, ct).ConfigureAwait(false);

        _previousThumbprint = null;
    }

    private async Task RecordAsync(EventCategory category, int machineId, TargetEnrollmentEventReferences references, CancellationToken ct)
    {
        await events.RecordAsync(new RecordEventRequest { Category = category, SpaceId = _ticket.SpaceId, MachineId = machineId, References = references }, ct).ConfigureAwait(false);
        await unitOfWork.SaveChangesAsync(ct).ConfigureAwait(false);
    }
}
