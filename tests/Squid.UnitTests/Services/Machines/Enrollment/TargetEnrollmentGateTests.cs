using System.Linq;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Time.Testing;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Account.ApiKeys;
using Squid.Core.Services.Deployments.Environments;
using Squid.Core.Services.Events;
using Squid.Core.Services.Machines.Enrollment;
using Squid.Core.Services.Machines.Exceptions;
using Squid.Message.Commands.Machine;
using Squid.Message.Enums;
using Squid.Message.Enums.AiAgents;
using Squid.Message.Enums.Events;
using Squid.Message.Models.Events;
using Squid.Message.Models.Machines;
using DeploymentEnvironment = Squid.Core.Persistence.Entities.Deployments.Environment;

namespace Squid.UnitTests.Services.Machines.Enrollment;

/// <summary>What a call presenting a target enrollment ticket may do: the registration it binds, once, or its own target again.</summary>
public class TargetEnrollmentGateTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);

    private readonly FakeTimeProvider _time = new(Now);
    private readonly InMemoryUses _uses = new();
    private readonly Mock<IIssuingApiKeyCheck> _issuingKey = new();
    private readonly Mock<IEventService> _events = new();
    private readonly DefaultHttpContext _http = new();

    public TargetEnrollmentGateTests()
    {
        _issuingKey.Setup(k => k.IsStillValidAsync(7, 12, It.IsAny<CancellationToken>())).ReturnsAsync(true);
    }

    // ── Without a ticket nothing changes ────────────────────────────────────

    [Fact]
    public async Task ACallWithoutATicket_PassesUntouched()
    {
        var gate = Gate();

        await gate.BeginAsync(new RegisterSshCommand(), CancellationToken.None);
        gate.EnsureRegistersOwnMachine(Existing(5));
        await gate.CompleteAsync(Registered(9), CancellationToken.None);
        await gate.AbandonAsync();

        gate.KeepsPlacement.ShouldBeFalse();
        _uses.Rows.ShouldBeEmpty();
    }

    // ── What the ticket binds ───────────────────────────────────────────────

    [Fact]
    public async Task AnyOtherMessage_IsOutsideTheTicket()
    {
        var gate = Gate(Ticket());

        (await Should.ThrowAsync<TargetEnrollmentOutsideTicketException>(() => gate.BeginAsync(new RegisterSshCommand { SpaceId = 1 }, CancellationToken.None))).Field.ShouldBe("operation");
    }

    [Theory]
    [InlineData("kind", "kind")]
    [InlineData("space", "space")]
    [InlineData("policy", "machine policy")]
    [InlineData("name", "name")]
    [InlineData("roles more", "roles")]
    [InlineData("roles less", "roles")]
    [InlineData("environments more", "environments")]
    [InlineData("environments less", "environments")]
    [InlineData("environment unknown", "environments")]
    public async Task ARegistration_NamingAnythingElse_IsOutsideTheTicket_AndTakesNothing(string change, string field)
    {
        var gate = Gate(Ticket(name: "web-1"));
        object registration = change switch
        {
            "kind" => new RegisterTentacleListeningCommand { SpaceId = 1, MachineName = "web-1", Roles = "web", Environments = "Dev,Test" },
            "space" => Polling(spaceId: 2),
            "policy" => Polling(policyId: 3),
            "name" => Polling(name: "web-2"),
            "roles more" => Polling(roles: "web,db"),
            "roles less" => Polling(roles: ""),
            "environments more" => Polling(environments: "Dev,Test,Prod"),
            "environments less" => Polling(environments: "Dev"),
            _ => Polling(environments: "Dev,Nowhere")
        };

        (await Should.ThrowAsync<TargetEnrollmentOutsideTicketException>(() => gate.BeginAsync(registration, CancellationToken.None))).Field.ShouldBe(field);
        _uses.Rows.ShouldBeEmpty();
    }

    [Fact]
    public async Task RolesAndEnvironments_MatchAsSets_InAnyOrderAndCase()
    {
        await Gate(Ticket(name: "web-1")).BeginAsync(Polling(roles: " WEB ", environments: "Test, Dev"), CancellationToken.None);

        _uses.Rows.ShouldContainKey("t-1");
    }

    [Fact]
    public async Task ATicketBindingASubscription_RefusesAnother()
    {
        var gate = Gate(Ticket(kind: CommunicationStyle.KubernetesAgent, subscriptionId: "sub-1"));

        (await Should.ThrowAsync<TargetEnrollmentOutsideTicketException>(() => gate.BeginAsync(Kubernetes("sub-2"), CancellationToken.None))).Field.ShouldBe("subscription id");
    }

    [Theory]
    [InlineData("https://db01.example:10933/", true)]
    [InlineData("https://DB01.example:10933/", true)]
    [InlineData("https://db02.example:10933/", false)]
    [InlineData("not a uri", false)]
    public async Task AListeningTicketBindingAHost_RefusesAnAddressOfAnotherHost(string uri, bool within)
    {
        var gate = Gate(Ticket(kind: CommunicationStyle.TentacleListening, listeningHost: "db01.example"));
        var registration = new RegisterTentacleListeningCommand { SpaceId = 1, Uri = uri, Roles = "web", Environments = "Dev,Test", Thumbprint = "AA" };

        if (within) await gate.BeginAsync(registration, CancellationToken.None);
        else (await Should.ThrowAsync<TargetEnrollmentOutsideTicketException>(() => gate.BeginAsync(registration, CancellationToken.None))).Field.ShouldBe("listening host");
    }

    // ── First use ───────────────────────────────────────────────────────────

    [Fact]
    public async Task AFirstUse_TakesTheTicket_EnrollsANewTarget_AndAuditsWhoIssuedIt()
    {
        var gate = Gate(Ticket());

        await gate.BeginAsync(Polling(), CancellationToken.None);
        gate.EnsureRegistersOwnMachine(null);
        gate.KeepsPlacement.ShouldBeFalse("a first use sets the placement the ticket binds");
        await gate.CompleteAsync(Registered(42), CancellationToken.None);

        _uses.Rows["t-1"].MachineId.ShouldBe(42);
        _events.Verify(e => e.RecordAsync(It.Is<RecordEventRequest>(r => r.Category == EventCategory.TargetEnrolled && r.MachineId == 42 && Refs(r).TicketId == "t-1" && Refs(r).IssuedByUserId == 7 && Refs(r).IssuedByApiKeyId == 12 && Refs(r).IssuedThrough == "Mcp"), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task AFirstUse_ThatWouldUpdateAnExistingTarget_IsRefused_AndGivesTheTicketBack()
    {
        var gate = Gate(Ticket());

        await gate.BeginAsync(Polling(), CancellationToken.None);

        Should.Throw<TargetEnrollmentOutsideTicketException>(() => gate.EnsureRegistersOwnMachine(Existing(5))).Field.ShouldStartWith("target");

        await gate.AbandonAsync();

        _uses.Rows.ShouldBeEmpty();
    }

    [Fact]
    public async Task AFirstUse_WhoseRegistrationAnsweredNoTarget_GivesTheTicketBack()
    {
        var gate = Gate(Ticket());

        await gate.BeginAsync(Polling(), CancellationToken.None);
        await gate.CompleteAsync(new RegisterMachineResponse(), CancellationToken.None);

        _uses.Rows.ShouldBeEmpty();
    }

    [Fact]
    public async Task AnExpiredTicket_EnrollsNothing()
    {
        var gate = Gate(Ticket());

        _time.SetUtcNow(Now.AddMinutes(30));

        await Should.ThrowAsync<TargetEnrollmentTicketExpiredException>(() => gate.BeginAsync(Polling(), CancellationToken.None));
        _uses.Rows.ShouldBeEmpty();
    }

    [Fact]
    public async Task ATicketWhoseIssuingKeyCanNoLongerCall_EnrollsNothing()
    {
        _issuingKey.Setup(k => k.IsStillValidAsync(7, 12, It.IsAny<CancellationToken>())).ReturnsAsync(false);

        await Should.ThrowAsync<TargetEnrollmentTicketInvalidException>(() => Gate(Ticket()).BeginAsync(Polling(), CancellationToken.None));
    }

    [Fact]
    public async Task ATicketAnotherRegistrationIsStillUsing_IsUsed()
    {
        _uses.Rows["t-1"] = new TargetEnrollmentTicketUse(null);

        await Should.ThrowAsync<TargetEnrollmentTicketUsedException>(() => Gate(Ticket()).BeginAsync(Polling(), CancellationToken.None));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(42)]
    public async Task ARevokedTicket_IsRefused_UsedOrNot(int? machineId)
    {
        _uses.Rows["t-1"] = new TargetEnrollmentTicketUse(machineId, Now);

        await Should.ThrowAsync<TargetEnrollmentTicketRevokedException>(() => Gate(Ticket()).BeginAsync(Polling(), CancellationToken.None));
    }

    // ── Its own target again ────────────────────────────────────────────────

    // Whatever became of the ticket's lifetime, its issuer's key or the bound environments' names: the target keeps the placement it has.
    [Fact]
    public async Task ItsOwnTarget_RegistersAgain_KeepingItsPlacement_EvenOnceTheTicketExpiredTheKeyIsGoneAndTheEnvironmentsWereRenamed()
    {
        _uses.Rows["t-1"] = new TargetEnrollmentTicketUse(42);
        _issuingKey.Setup(k => k.IsStillValidAsync(7, 12, It.IsAny<CancellationToken>())).ReturnsAsync(false);
        _time.SetUtcNow(Now.AddDays(90));
        var gate = Gate(Ticket());

        await gate.BeginAsync(Polling(environments: "Renamed,Deleted", roles: "whatever"), CancellationToken.None);
        gate.EnsureRegistersOwnMachine(Existing(42));
        await gate.CompleteAsync(Registered(42), CancellationToken.None);

        gate.KeepsPlacement.ShouldBeTrue();
        _events.Verify(e => e.RecordAsync(It.IsAny<RecordEventRequest>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(43)]
    [InlineData(null)]
    public async Task AUsedTicket_CannotRegisterAnyOtherTarget_NorRecreateADeletedOne(int? existing)
    {
        _uses.Rows["t-1"] = new TargetEnrollmentTicketUse(42);
        var gate = Gate(Ticket());

        await gate.BeginAsync(Polling(), CancellationToken.None);

        Should.Throw<TargetEnrollmentTicketUsedException>(() => gate.EnsureRegistersOwnMachine(existing == null ? null : Existing(existing.Value)));
    }

    // A Tentacle keeps its certificate (on a volume, or it never registers again): a new one under its ticket is someone else.
    [Fact]
    public async Task ATentacleRegisteringAgain_WithAnotherCertificate_IsRefused()
    {
        _uses.Rows["t-1"] = new TargetEnrollmentTicketUse(42);
        var gate = Gate(Ticket());

        await gate.BeginAsync(Polling(thumbprint: "BB"), CancellationToken.None);

        Should.Throw<TargetEnrollmentOutsideTicketException>(() => gate.EnsureRegistersOwnMachine(Existing(42, thumbprint: "AA"))).Field.ShouldStartWith("certificate thumbprint");
    }

    // A Kubernetes agent makes a new certificate on every start of its pod: allowed, warned about, and audited by fingerprint.
    [Fact]
    public async Task AKubernetesAgentRegisteringAgain_WithANewCertificate_IsAllowed_AndAudited()
    {
        _uses.Rows["t-1"] = new TargetEnrollmentTicketUse(42);
        var gate = Gate(Ticket(kind: CommunicationStyle.KubernetesAgent, subscriptionId: "sub-1"));

        await gate.BeginAsync(Kubernetes("sub-1", thumbprint: "BBBBBBBBBBBBBBBBBBBB"), CancellationToken.None);
        gate.EnsureRegistersOwnMachine(Existing(42, thumbprint: "AAAAAAAAAAAAAAAAAAAA"));
        await gate.CompleteAsync(Registered(42), CancellationToken.None);

        _events.Verify(e => e.RecordAsync(It.Is<RecordEventRequest>(r => r.Category == EventCategory.TargetReEnrolled && r.MachineId == 42 && Refs(r).PreviousThumbprint == "AAAAAAAAAAAA" && Refs(r).Thumbprint == "BBBBBBBBBBBB" && Refs(r).TicketId == "t-1"), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task AKubernetesAgentRegisteringAgain_WithItsCertificate_IsNotAudited()
    {
        _uses.Rows["t-1"] = new TargetEnrollmentTicketUse(42);
        var gate = Gate(Ticket(kind: CommunicationStyle.KubernetesAgent, subscriptionId: "sub-1"));

        await gate.BeginAsync(Kubernetes("sub-1", thumbprint: "AA"), CancellationToken.None);
        gate.EnsureRegistersOwnMachine(Existing(42, thumbprint: "AA"));
        await gate.CompleteAsync(Registered(42), CancellationToken.None);

        _events.Verify(e => e.RecordAsync(It.IsAny<RecordEventRequest>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // The registration's own check never lets a ticketed call through that the pipe did not hold first.
    [Fact]
    public void ATicketedRegistration_ThePipeDidNotHold_IsRefused() => Should.Throw<TargetEnrollmentOutsideTicketException>(() => Gate(Ticket()).EnsureRegistersOwnMachine(null)).Field.ShouldBe("operation");

    // ── Helpers ─────────────────────────────────────────────────────────────

    private TargetEnrollmentGate Gate(TargetEnrollmentTicketPayload ticket = null)
    {
        if (ticket != null) _http.Features.Set<ITargetEnrollmentTicketFeature>(new TargetEnrollmentTicketFeature(new TargetEnrollmentTicketCaller(ticket, ticket.UserId, "owner", false)));

        var environments = new Mock<IEnvironmentDataProvider>();

        environments.Setup(e => e.GetEnvironmentsByNamesAsync(It.IsAny<List<string>>(), 1, It.IsAny<CancellationToken>())).ReturnsAsync((List<string> names, int _, CancellationToken _) => Known.Where(e => names.Contains(e.Name)).ToList());

        return new TargetEnrollmentGate(_uses, _issuingKey.Object, environments.Object, _events.Object, Mock.Of<IUnitOfWork>(), new HttpContextAccessor { HttpContext = _http }, _time);
    }

    private static TargetEnrollmentEventReferences Refs(RecordEventRequest request) => (TargetEnrollmentEventReferences)request.References;

    private static readonly DeploymentEnvironment[] Known = [new() { Id = 4, Name = "Dev", SpaceId = 1 }, new() { Id = 5, Name = "Test", SpaceId = 1 }, new() { Id = 6, Name = "Prod", SpaceId = 1 }];

    private static TargetEnrollmentTicketPayload Ticket(CommunicationStyle kind = CommunicationStyle.TentaclePolling, string name = null, string subscriptionId = null, string listeningHost = null) => new()
    {
        Id = "t-1",
        UserId = 7,
        ApiKeyId = 12,
        Origin = CallerOrigin.Mcp,
        SpaceId = 1,
        Kind = kind,
        EnvironmentIds = [4, 5],
        Roles = ["web"],
        MachineName = name,
        SubscriptionId = subscriptionId,
        ListeningHostName = listeningHost,
        ExpiresAt = Now.AddMinutes(30).ToUnixTimeSeconds()
    };

    private static Machine Existing(int id, string thumbprint = "AA") => new() { Id = id, Endpoint = $"{{\"Thumbprint\":\"{thumbprint}\"}}" };

    private static RegisterTentaclePollingCommand Polling(int spaceId = 1, int? policyId = null, string name = "web-1", string roles = "web", string environments = "Dev,Test", string thumbprint = "AA") => new() { SpaceId = spaceId, MachinePolicyId = policyId, MachineName = name, Roles = roles, Environments = environments, SubscriptionId = "sub-x", Thumbprint = thumbprint };

    private static RegisterKubernetesAgentCommand Kubernetes(string subscriptionId, string thumbprint = "AA") => new() { SpaceId = 1, SubscriptionId = subscriptionId, Roles = "web", Environments = "Dev,Test", Thumbprint = thumbprint };

    private static RegisterMachineResponse Registered(int machineId) => new() { Data = new RegisterMachineResponseData { MachineId = machineId } };

    private sealed class InMemoryUses : ITargetEnrollmentTicketUses
    {
        public Dictionary<string, TargetEnrollmentTicketUse> Rows { get; } = new();

        public Task<bool> TryTakeAsync(TargetEnrollmentTicketPayload ticket, CancellationToken ct) => Task.FromResult(Rows.TryAdd(ticket.Id, new TargetEnrollmentTicketUse(null)));

        public Task CompleteAsync(TargetEnrollmentTicketPayload ticket, int machineId, CancellationToken ct)
        {
            Rows[ticket.Id] = new TargetEnrollmentTicketUse(machineId);

            return Task.CompletedTask;
        }

        public Task ReleaseAsync(TargetEnrollmentTicketPayload ticket, CancellationToken ct)
        {
            if (Rows.TryGetValue(ticket.Id, out var use) && use is { MachineId: null, IsRevoked: false }) Rows.Remove(ticket.Id);

            return Task.CompletedTask;
        }

        public Task<TargetEnrollmentTicketUse> FindAsync(string ticketId, CancellationToken ct) => Task.FromResult(Rows.GetValueOrDefault(ticketId));

        public Task<TargetEnrollmentTicketUse> RevokeAsync(string ticketId, int spaceId, int revokedBy, CancellationToken ct) => throw new NotSupportedException();
    }
}
