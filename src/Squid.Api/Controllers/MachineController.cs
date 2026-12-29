using Squid.Api.Authentication.EnrollmentTicket;
using Squid.Api.LiveEvents;
using Squid.Api.Routing;
using Squid.Core.Services.LiveEvents;
using Squid.Core.Services.Machines.Upgrade;
using Squid.Message.Commands.Machine;
using Squid.Message.Models.Machines;
using Squid.Message.Requests.Machines;
using Microsoft.AspNetCore.Authorization;

namespace Squid.Api.Controllers;

[Authorize]
[ApiController]
[Route("api/machines")]
[CanonicalRoutes("2026-12-01")]
public class MachineController : ControllerBase
{
    private readonly IMediator _mediator;
    private readonly ILiveStreams _live;
    private readonly IMachineUpgradeFeed _upgrades;

    public MachineController(IMediator mediator, ILiveStreams live, IMachineUpgradeFeed upgrades)
    {
        _mediator = mediator;
        _live = live;
        _upgrades = upgrades;
    }

    [HttpPost("register/kubernetes-agent")]
    [AcceptsEnrollmentTicket]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(RegisterMachineResponse))]
    public async Task<IActionResult> RegisterKubernetesAgentAsync([FromBody] RegisterKubernetesAgentCommand command, CancellationToken ct)
    {
        var response = await _mediator.SendAsync<RegisterKubernetesAgentCommand, RegisterMachineResponse>(command, ct).ConfigureAwait(false);

        return Ok(response);
    }

    [HttpPost("register/kubernetes-api")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(RegisterMachineResponse))]
    public async Task<IActionResult> RegisterKubernetesApiAsync([FromBody] RegisterKubernetesApiCommand command, CancellationToken ct)
    {
        var response = await _mediator.SendAsync<RegisterKubernetesApiCommand, RegisterMachineResponse>(command, ct).ConfigureAwait(false);

        return Ok(response);
    }

    [HttpPost("register/openclaw")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(RegisterMachineResponse))]
    public async Task<IActionResult> RegisterOpenClawAsync([FromBody] RegisterOpenClawCommand command, CancellationToken ct)
    {
        var response = await _mediator.SendAsync<RegisterOpenClawCommand, RegisterMachineResponse>(command, ct).ConfigureAwait(false);

        return Ok(response);
    }

    [HttpPost("register/ssh")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(RegisterMachineResponse))]
    public async Task<IActionResult> RegisterSshAsync([FromBody] RegisterSshCommand command, CancellationToken ct)
    {
        var response = await _mediator.SendAsync<RegisterSshCommand, RegisterMachineResponse>(command, ct).ConfigureAwait(false);

        return Ok(response);
    }

    [HttpPost("register/tentacle-polling")]
    [AcceptsEnrollmentTicket]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(RegisterMachineResponse))]
    public async Task<IActionResult> RegisterTentaclePollingAsync([FromBody] RegisterTentaclePollingCommand command, CancellationToken ct)
    {
        var response = await _mediator.SendAsync<RegisterTentaclePollingCommand, RegisterMachineResponse>(command, ct).ConfigureAwait(false);

        return Ok(response);
    }

    [HttpPost("register/tentacle-listening")]
    [AcceptsEnrollmentTicket]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(RegisterMachineResponse))]
    public async Task<IActionResult> RegisterTentacleListeningAsync([FromBody] RegisterTentacleListeningCommand command, CancellationToken ct)
    {
        var response = await _mediator.SendAsync<RegisterTentacleListeningCommand, RegisterMachineResponse>(command, ct).ConfigureAwait(false);

        return Ok(response);
    }

    [HttpPost("generate-tentacle-install-script")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GenerateTentacleInstallScriptResponse))]
    public async Task<IActionResult> GenerateTentacleInstallScriptAsync([FromBody] GenerateTentacleInstallScriptCommand command, CancellationToken ct)
    {
        var response = await _mediator.SendAsync<GenerateTentacleInstallScriptCommand, GenerateTentacleInstallScriptResponse>(command, ct).ConfigureAwait(false);

        return Ok(response);
    }

    [HttpPost("generate-kubernetes-agent-install-script")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GenerateKubernetesAgentInstallScriptResponse))]
    public async Task<IActionResult> GenerateKubernetesAgentInstallScriptAsync([FromBody] GenerateKubernetesAgentInstallScriptCommand command, CancellationToken ct)
    {
        var response = await _mediator.SendAsync<GenerateKubernetesAgentInstallScriptCommand, GenerateKubernetesAgentInstallScriptResponse>(command, ct).ConfigureAwait(false);

        return Ok(response);
    }

    [HttpPost("generate-kubernetes-agent-upgrade-script")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GenerateKubernetesAgentUpgradeScriptResponse))]
    public async Task<IActionResult> GenerateKubernetesAgentUpgradeScriptAsync([FromBody] GenerateKubernetesAgentUpgradeScriptCommand command, CancellationToken ct)
    {
        var response = await _mediator.SendAsync<GenerateKubernetesAgentUpgradeScriptCommand, GenerateKubernetesAgentUpgradeScriptResponse>(command, ct).ConfigureAwait(false);

        return Ok(response);
    }
    
    // ── Connecting targets ───────────────────────────────────────────────────
    // Canonical-only twins of the registration routes above: those stay legacy routes with no successor, since agents and install scripts in
    // the field call them, so they never answer with deprecation headers. These send the same message the same way. The install scripts get
    // no canonical route: they hand out the shared bootstrap key, which an AI agent must never be able to plan its way to. An agent gets an
    // enrollment ticket instead: install commands carrying a one-time ticket that only the registration of that one target accepts (the
    // registrations a ticket can authorize carry [AcceptsEnrollmentTicket], legacy and canonical alike, since the installers call the legacy ones).

    [CanonicalRoute("POST", "enrollment-tickets")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(CreateTargetEnrollmentTicketResponse))]
    public async Task<IActionResult> CreateTargetEnrollmentTicketAsync([FromBody] CreateTargetEnrollmentTicketCommand command, CancellationToken ct)
    {
        var response = await _mediator.SendAsync<CreateTargetEnrollmentTicketCommand, CreateTargetEnrollmentTicketResponse>(command, ct).ConfigureAwait(false);

        return Ok(response);
    }

    [CanonicalRoute("POST", "enrollment-tickets/{ticketId}/revocations")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(RevokeTargetEnrollmentTicketResponse))]
    public async Task<IActionResult> RevokeTargetEnrollmentTicketAsync([FromBody] RevokeTargetEnrollmentTicketCommand command, CancellationToken ct)
    {
        var response = await _mediator.SendAsync<RevokeTargetEnrollmentTicketCommand, RevokeTargetEnrollmentTicketResponse>(command, ct).ConfigureAwait(false);

        return Ok(response);
    }

    [CanonicalRoute("POST", "registrations/kubernetes-agent")]
    [AcceptsEnrollmentTicket]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(RegisterMachineResponse))]
    public Task<IActionResult> CreateKubernetesAgentRegistrationAsync([FromBody] RegisterKubernetesAgentCommand command, CancellationToken ct) => RegisterKubernetesAgentAsync(command, ct);

    [CanonicalRoute("POST", "registrations/kubernetes-api")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(RegisterMachineResponse))]
    public Task<IActionResult> CreateKubernetesApiRegistrationAsync([FromBody] RegisterKubernetesApiCommand command, CancellationToken ct) => RegisterKubernetesApiAsync(command, ct);

    [CanonicalRoute("POST", "registrations/openclaw")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(RegisterMachineResponse))]
    public Task<IActionResult> CreateOpenClawRegistrationAsync([FromBody] RegisterOpenClawCommand command, CancellationToken ct) => RegisterOpenClawAsync(command, ct);

    [CanonicalRoute("POST", "registrations/ssh")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(RegisterMachineResponse))]
    public Task<IActionResult> CreateSshRegistrationAsync([FromBody] RegisterSshCommand command, CancellationToken ct) => RegisterSshAsync(command, ct);

    [CanonicalRoute("POST", "registrations/tentacle-polling")]
    [AcceptsEnrollmentTicket]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(RegisterMachineResponse))]
    public Task<IActionResult> CreateTentaclePollingRegistrationAsync([FromBody] RegisterTentaclePollingCommand command, CancellationToken ct) => RegisterTentaclePollingAsync(command, ct);

    [CanonicalRoute("POST", "registrations/tentacle-listening")]
    [AcceptsEnrollmentTicket]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(RegisterMachineResponse))]
    public Task<IActionResult> CreateTentacleListeningRegistrationAsync([FromBody] RegisterTentacleListeningCommand command, CancellationToken ct) => RegisterTentacleListeningAsync(command, ct);

    [HttpPost("update")]
    [CanonicalRoute("PUT", "{id:int}")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(UpdateMachineResponse))]
    public async Task<IActionResult> UpdateMachineAsync([FromBody] UpdateMachineCommand command, CancellationToken ct)
    {
        var response = await _mediator.SendAsync<UpdateMachineCommand, UpdateMachineResponse>(command, ct).ConfigureAwait(false);

        return Ok(response);
    }

    [HttpGet("list")]
    [SucceededBy(nameof(ListMachinesAsync))]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetMachinesResponse))]
    public async Task<IActionResult> GetMachinesAsync([FromQuery] GetMachinesRequest request, CancellationToken ct)
    {
        var response = await _mediator.RequestAsync<GetMachinesRequest, GetMachinesResponse>(request, ct).ConfigureAwait(false);

        return Ok(response);
    }

    [CanonicalRoute("GET", "")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(ListMachinesResponse))]
    public async Task<IActionResult> ListMachinesAsync([FromQuery] ListMachinesRequest request, CancellationToken ct)
    {
        var response = await _mediator.RequestAsync<ListMachinesRequest, ListMachinesResponse>(request, ct).ConfigureAwait(false);

        return Ok(response);
    }

    [CanonicalRoute("GET", "{id:int}")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetMachineResponse))]
    public async Task<IActionResult> GetMachineAsync([FromQuery] GetMachineRequest request, CancellationToken ct)
    {
        var response = await _mediator.RequestAsync<GetMachineRequest, GetMachineResponse>(request, ct).ConfigureAwait(false);

        return Ok(response);
    }

    [HttpPost("delete")]
    [CanonicalRoute("DELETE", "{id:int}")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(DeleteMachinesResponse))]
    public async Task<IActionResult> DeleteMachinesAsync([FromBody] DeleteMachinesCommand command, CancellationToken ct)
    {
        var response = await _mediator.SendAsync<DeleteMachinesCommand, DeleteMachinesResponse>(command, ct).ConfigureAwait(false);

        return Ok(response);
    }

    [HttpGet("latest-agent-version")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetLatestKubernetesAgentVersionResponse))]
    public async Task<IActionResult> GetLatestKubernetesAgentVersionAsync(CancellationToken ct)
    {
        var response = await _mediator.RequestAsync<GetLatestKubernetesAgentVersionRequest, GetLatestKubernetesAgentVersionResponse>(new GetLatestKubernetesAgentVersionRequest(), ct).ConfigureAwait(false);

        return Ok(response);
    }

    [HttpGet("tentacle-downloads")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetTentacleDownloadsResponse))]
    public async Task<IActionResult> GetTentacleDownloadsAsync([FromQuery] GetTentacleDownloadsRequest request, CancellationToken ct)
    {
        var response = await _mediator.RequestAsync<GetTentacleDownloadsRequest, GetTentacleDownloadsResponse>(request ?? new GetTentacleDownloadsRequest(), ct).ConfigureAwait(false);

        return Ok(response);
    }

    [HttpGet("connection-status")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetConnectionStatusResponse))]
    public async Task<IActionResult> GetConnectionStatusAsync([FromQuery] GetConnectionStatusRequest request, CancellationToken ct)
    {
        var response = await _mediator.RequestAsync<GetConnectionStatusRequest, GetConnectionStatusResponse>(request, ct).ConfigureAwait(false);

        return Ok(response);
    }

    /// <summary>Tests a brand-new, unsaved Kubernetes API target (the register payload): runs the real health check, records nothing.</summary>
    [HttpPost("test-connection/kubernetes-api")]
    [CanonicalRoute("POST", "connection-tests/kubernetes-api")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(TestKubernetesApiConnectionResponse))]
    public async Task<IActionResult> TestKubernetesApiConnectionAsync([FromBody] TestKubernetesApiConnectionCommand command, CancellationToken ct)
    {
        var response = await _mediator.SendAsync<TestKubernetesApiConnectionCommand, TestKubernetesApiConnectionResponse>(command, ct).ConfigureAwait(false);

        return Ok(response);
    }

    /// <summary>Tests unsaved edits of a saved Kubernetes API target (applied over it as saving would): runs the real health check, records nothing.</summary>
    [HttpPost("{machineId:int}/test-connection/draft")]
    [CanonicalRoute("POST", "{machineId:int}/connection-tests/draft")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(TestMachineConnectionDraftResponse))]
    public async Task<IActionResult> TestMachineConnectionDraftAsync([FromRoute] int machineId, [FromBody] TestMachineConnectionDraftCommand command, CancellationToken ct)
    {
        var response = await _mediator.SendAsync<TestMachineConnectionDraftCommand, TestMachineConnectionDraftResponse>(command with { MachineId = machineId }, ct).ConfigureAwait(false);

        return Ok(response);
    }

    /// <summary>Tests a saved target: its manual health check (recorded), with a plain-language cause.</summary>
    [HttpPost("{machineId:int}/test-connection")]
    [CanonicalRoute("POST", "{machineId:int}/connection-tests")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(TestMachineConnectionResponse))]
    public async Task<IActionResult> TestMachineConnectionAsync([FromRoute] int machineId, CancellationToken ct)
    {
        var response = await _mediator.SendAsync<TestMachineConnectionCommand, TestMachineConnectionResponse>(new TestMachineConnectionCommand { MachineId = machineId }, ct).ConfigureAwait(false);

        return Ok(response);
    }

    /// <summary>Whether the apps of a server get https addresses, how far turning it on is, and why it did not work.</summary>
    [CanonicalRoute("GET", "{machineId:int}/https")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetServerHttpsResponse))]
    public async Task<IActionResult> GetServerHttpsAsync([FromRoute] int machineId, CancellationToken ct)
    {
        var response = await _mediator.RequestAsync<GetServerHttpsRequest, GetServerHttpsResponse>(new GetServerHttpsRequest { MachineId = machineId }, ct).ConfigureAwait(false);

        return Ok(response);
    }

    /// <summary>Starts a web server on ports 80 and 443 that gives the apps https addresses. Answers at once; the GET says how it went.</summary>
    [CanonicalRoute("PUT", "{machineId:int}/https")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(TurnOnServerHttpsResponse))]
    public async Task<IActionResult> TurnOnServerHttpsAsync([FromBody] TurnOnServerHttpsCommand command, CancellationToken ct)
    {
        var response = await _mediator.SendAsync<TurnOnServerHttpsCommand, TurnOnServerHttpsResponse>(command, ct).ConfigureAwait(false);

        return Ok(response);
    }

    /// <summary>Gives back ports 80 and 443. Answers at once; the GET says how it went.</summary>
    [CanonicalRoute("DELETE", "{machineId:int}/https")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(TurnOffServerHttpsResponse))]
    public async Task<IActionResult> TurnOffServerHttpsAsync([FromRoute] int machineId, CancellationToken ct)
    {
        var response = await _mediator.SendAsync<TurnOffServerHttpsCommand, TurnOffServerHttpsResponse>(new TurnOffServerHttpsCommand { MachineId = machineId }, ct).ConfigureAwait(false);

        return Ok(response);
    }

    [HttpPost("{machineId:int}/health-check")]
    [CanonicalRoute("POST", "{machineId:int}/health-checks")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(RunMachineHealthCheckResponse))]
    public async Task<IActionResult> RunHealthCheckAsync(int machineId, CancellationToken ct)
    {
        var command = new RunMachineHealthCheckCommand { MachineId = machineId };
        var response = await _mediator.SendAsync<RunMachineHealthCheckCommand, RunMachineHealthCheckResponse>(command, ct).ConfigureAwait(false);

        return Ok(response);
    }

    /// <summary>
    /// Triggers an in-place self-upgrade of the agent on the target machine.
    /// Per-target dispatch is via <c>IMachineUpgradeStrategy</c> (Linux
    /// Tentacle delivers a bash script over Halibut; Kubernetes Agent will
    /// helm-upgrade the chart in).
    /// </summary>
    /// <summary>
    /// Read-only "can this machine be upgraded right now?" probe powering
    /// the FE's per-row upgrade-available badge. No side effects — no lock,
    /// no dispatch.
    /// </summary>
    [HttpGet("{machineId:int}/upgrade-info")]
    [CanonicalRoute("GET", "{machineId:int}/upgrade-info")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetUpgradeInfoResponse))]
    public async Task<IActionResult> GetUpgradeInfoAsync(int machineId, CancellationToken ct)
    {
        var request = new GetUpgradeInfoRequest { MachineId = machineId };

        var response = await _mediator.RequestAsync<GetUpgradeInfoRequest, GetUpgradeInfoResponse>(request, ct).ConfigureAwait(false);

        return Ok(response);
    }

    /// <summary>
    /// Real-time upgrade progress timeline (B2, 1.5.x). Returns the
    /// chronological list of events emitted by the agent during the most
    /// recent upgrade attempt — start, method-selected, scope-exec,
    /// restart-start, healthz-pass, success (or failure-path equivalents).
    /// FE polls this every 2-3s during an active upgrade to stream a live
    /// progress narrative into the task activity log.
    ///
    /// <para>Empty events list when no upgrade has been attempted, the
    /// agent is on 1.4.x (pre-events-file), or the server pod restarted
    /// recently (cache cold; refills on next health check).</para>
    /// </summary>
    [HttpGet("{machineId:int}/upgrade-events")]
    [CanonicalRoute("GET", "{machineId:int}/upgrade-events")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetUpgradeEventTimelineResponse))]
    public async Task<IActionResult> GetUpgradeEventTimelineAsync(int machineId, CancellationToken ct)
    {
        var request = new GetUpgradeEventTimelineRequest { MachineId = machineId };

        var response = await _mediator.RequestAsync<GetUpgradeEventTimelineRequest, GetUpgradeEventTimelineResponse>(request, ct).ConfigureAwait(false);

        return Ok(response);
    }

    /// <summary>
    /// The machine's latest agent upgrade as it happens, as server-sent events: a <c>snapshot</c> with its steps and log, now and each time they changed. The stream stays open until you leave it: an upgrade
    /// is over when its last step says so. An <c>ended</c> event says why a stream closed before that. For whoever may read the machine.
    /// </summary>
    [CanonicalRoute("GET", "{machineId:int}/upgrade-progress")]
    [Produces(ServerSentEvents.ContentType)]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(MachineUpgradeLiveDto))]
    public Task GetUpgradeProgressAsync([FromRoute] int machineId) => _live.AnswerAsync(HttpContext, LiveTopic.MachineUpgrade(machineId), (mediator, ct) => ReadUpgradeAsync(mediator, machineId, ct), ct => _upgrades.FollowAsync(machineId, ct));

    private static Task ReadUpgradeAsync(IMediator mediator, int machineId, CancellationToken ct) => mediator.RequestAsync<GetUpgradeEventTimelineRequest, GetUpgradeEventTimelineResponse>(new GetUpgradeEventTimelineRequest { MachineId = machineId }, ct);

    // A bounded long poll (at most 25 seconds): answers once the upgrade ended; the request's abort ends the wait.
    [CanonicalRoute("GET", "{machineId:int}/upgrade-wait")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(WaitMachineUpgradeResponse))]
    public async Task<IActionResult> WaitUpgradeAsync([FromQuery] WaitMachineUpgradeRequest request, CancellationToken ct)
    {
        var response = await _mediator.RequestAsync<WaitMachineUpgradeRequest, WaitMachineUpgradeResponse>(request, ct).ConfigureAwait(false);

        return Ok(response);
    }

    /// <summary>
    /// Phase B bash log for the most recent upgrade attempt (B4, 1.6.0).
    /// Operator clicks "View full log" on a failed task → FE calls this
    /// endpoint → gets the full <c>/var/log/squid-tentacle-upgrade.log</c>
    /// content as captured by the last health check (typically sub-minute
    /// freshness). Tail-truncated to 50 KB at the agent side; beyond that
    /// operators can SSH for the on-disk original.
    /// </summary>
    [HttpGet("{machineId:int}/upgrade-log")]
    [CanonicalRoute("GET", "{machineId:int}/upgrade-log")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetUpgradeLogResponse))]
    public async Task<IActionResult> GetUpgradeLogAsync(int machineId, CancellationToken ct)
    {
        var request = new GetUpgradeLogRequest { MachineId = machineId };

        var response = await _mediator.RequestAsync<GetUpgradeLogRequest, GetUpgradeLogResponse>(request, ct).ConfigureAwait(false);

        return Ok(response);
    }

    /// <summary>
    /// The machine's REAL Halibut connection log — the transport-level events
    /// the server runtime recorded for this agent's endpoint (opening a new
    /// connection, TLS/security negotiation, message exchange, listener accept,
    /// errors). The genuine "why is this agent connected / why did it fail",
    /// versus the health-status summary which only reflects the last Capabilities
    /// probe. In-memory recent-events buffer (not persisted across restarts).
    /// </summary>
    [HttpGet("{machineId:int}/connection-log")]
    [CanonicalRoute("GET", "{machineId:int}/connection-log")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetMachineConnectionLogResponse))]
    public async Task<IActionResult> GetConnectionLogAsync([FromRoute] int machineId, [FromQuery] GetMachineConnectionLogRequest request, CancellationToken ct)
    {
        request.MachineId = machineId;   // route value is authoritative over any query binding

        var response = await _mediator.RequestAsync<GetMachineConnectionLogRequest, GetMachineConnectionLogResponse>(request, ct).ConfigureAwait(false);

        return Ok(response);
    }

    /// <summary>
    /// agent-reported upgrade-status snapshot for the
    /// most recent upgrade attempt. Exposes the structured <c>ExitCode</c>
    /// field that <c>GET /upgrade-events</c> (event stream) and
    /// <c>GET /upgrade-log</c> (raw text) silently drop. Operators
    /// investigating a Phase B failure on Windows / Linux see exit codes
    /// like <c>7</c> (SHA256 mismatch), <c>14</c> (no install method
    /// matched), <c>15</c> (insufficient privileges, Windows-only) directly
    /// without grepping the log file.
    ///
    /// <para>Empty <c>Status</c> field on the response when no upgrade
    /// has ever run on this machine, the agent's <c>last-upgrade.json</c>
    /// file is missing, or the server pod restarted recently (cache
    /// cold; refills on next health check).</para>
    /// </summary>
    [HttpGet("{machineId:int}/upgrade-status")]
    [CanonicalRoute("GET", "{machineId:int}/upgrade-status")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetUpgradeStatusResponse))]
    public async Task<IActionResult> GetUpgradeStatusAsync(int machineId, CancellationToken ct)
    {
        var request = new GetUpgradeStatusRequest { MachineId = machineId };

        var response = await _mediator.RequestAsync<GetUpgradeStatusRequest, GetUpgradeStatusResponse>(request, ct).ConfigureAwait(false);

        return Ok(response);
    }

    [HttpPost("{machineId:int}/upgrade")]
    [CanonicalRoute("POST", "{machineId:int}/upgrades")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(UpgradeMachineResponse))]
    public async Task<IActionResult> UpgradeMachineAsync(int machineId, [FromBody] UpgradeMachineCommand body, CancellationToken ct)
    {
        // Body is optional — operator may POST {} to let the server
        // auto-resolve the latest published Tentacle via
        // ITentacleVersionRegistry. Bind path id over body id so
        // /{id}/upgrade is canonical and a stale body MachineId can't
        // cross-target a different machine.
        var command = body ?? new UpgradeMachineCommand();
        command.MachineId = machineId;

        // Partial mitigation for audit H-19: drop any body-supplied SpaceId
        // so the mediator's SpaceIdInjectionSpecification falls through to
        // the X-Space-Id HTTP header. This removes the JSON-body vector
        // for cross-space privilege escalation, though the underlying
        // framework issue (permission check runs BEFORE resource lookup,
        // so a spoofed header can still target a machine outside the
        // user's space) requires a framework-level fix tracked separately.
        command.SpaceId = null;

        var response = await _mediator.SendAsync<UpgradeMachineCommand, UpgradeMachineResponse>(command, ct).ConfigureAwait(false);

        return Ok(response);
    }
}
