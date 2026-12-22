using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Shouldly;
using Squid.Core.Persistence;
using Squid.Core.Persistence.Db;
using Squid.Core.Services.Account.ApiKeys;
using Squid.Core.Services.DataSeeding;
using Squid.Core.Services.Machines.Enrollment;
using Squid.E2ETests.Infrastructure;
using Squid.E2ETests.Routing;
using Squid.Message.Constants;
using Squid.Message.Enums.Account;
using Squid.Message.Models.Machines;
using Squid.Tentacle.Configuration;
using Squid.Tentacle.Registration;
using Xunit;

namespace Squid.E2ETests.AiAgents;

/// <summary>
/// High fidelity: target enrollment tickets end to end, over HTTP through the production API host (API-key authentication, the ticket scheme,
/// the real operation binder and plan service, the whole Mediator pipe with the AI-agent gate and the enrollment gate, the exception filter) on
/// a TestServer over a real, isolated Postgres database. A Space Owner's AiAgent key plans and applies a ticket, takes the ticket out of the
/// install command it got, and registers the target the way the installed agent does: the real <see cref="TentacleRegistrationClient"/> of the
/// Tentacle (polling, Kubernetes agent) sending <c>X-API-KEY</c> to the legacy route, or the listening registrar's payload. The ticket enrolls one
/// target in exactly the bound environments and roles; any other use is refused, on every route.
/// </summary>
[Trait("Category", "AiAgentE2E")]
public class TargetEnrollmentTicketE2ETests : IClassFixture<ApiHostE2EFixture<TargetEnrollmentTicketE2ETests>>, IAsyncLifetime
{
    private const string Plans = "/api/v2/plans";
    private const string ApplyPath = "/api/v2/plans/apply";
    private const string OperationId = "Machine_CreateTargetEnrollmentTicket";
    private const string ServerUrl = "https://squid.example";
    private const string CommsUrl = "https://squid.example:10943";
    private const int High = 3;
    private const int IssuedCategory = 27;
    private const int EnrolledCategory = 28;
    private const int ReEnrolledCategory = 29;

    private static readonly Regex TicketInCommand = new(@"sqe1\.[A-Za-z0-9_\-]+\.[A-Za-z0-9_\-]+", RegexOptions.Compiled);
    private static readonly Regex BootstrapKey = new("API-[A-Z0-9]{32}", RegexOptions.Compiled);

    private static readonly string[] EnrollableRoutes =
    [
        "POST api/machines/register/kubernetes-agent", "POST api/machines/register/tentacle-polling", "POST api/machines/register/tentacle-listening",
        "POST api/v2/machines/registrations/kubernetes-agent", "POST api/v2/machines/registrations/tentacle-polling", "POST api/v2/machines/registrations/tentacle-listening"
    ];

    private readonly ApiHostE2EFixture<TargetEnrollmentTicketE2ETests> _fixture;
    private readonly CapturingLogSink _logs = new();

    private RoutingCaller _owner;
    private RoutingCaller _agent;
    private int _ownerId;
    private (int Id, string Name) _web;
    private (int Id, string Name) _api;

    public TargetEnrollmentTicketE2ETests(ApiHostE2EFixture<TargetEnrollmentTicketE2ETests> fixture)
    {
        _fixture = fixture;
    }

    public async Task InitializeAsync()
    {
        MultiplexCapturingSink.Instance.Register(_logs);

        _owner = await RoutingTestUsers.CreateCallerAsync(_fixture, BuiltInRoles.SpaceOwner, [], 1);
        _agent = _owner with { ApiKey = await CreateAgentKeyAsync(_owner) };
        _ownerId = (await _fixture.GetUserByApiKeyAsync(_owner.ApiKey))!.Id;
        _web = await CreateEnvironmentAsync("enroll-web");
        _api = await CreateEnvironmentAsync("enroll-api");
    }

    public Task DisposeAsync()
    {
        MultiplexCapturingSink.Instance.Unregister(_logs);

        return Task.CompletedTask;
    }

    // ── The agent's path, the installer's registration ─────────────────────

    [Fact]
    public async Task APollingTentacle_IsEnrolledOnce_ThroughATicketAnAgentPlanned_AsItsInstallerRegisters()
    {
        var issued = await PlanAndApplyAsync(new { kind = "TentaclePolling", environmentIds = new[] { _web.Id, _api.Id }, roles = new[] { "web", "worker" }, serverUrl = ServerUrl, serverCommsUrl = CommsUrl });
        var ticket = TicketOf(issued, "linux-binary");
        var linux = CommandOf(issued, "linux-binary");
        var ticketId = issued["ticketId"]!.GetValue<string>();

        issued["installCommands"]!.AsArray().Select(c => c!["id"]!.GetValue<string>()).ShouldBe(["linux-binary", "linux-docker-compose", "linux-docker-run", "windows-powershell"], ignoreOrder: true);
        issued["installCommands"]!.AsArray().ShouldAllBe(c => c!["content"]!.GetValue<string>().Contains(ticket) && !BootstrapKey.IsMatch(c["content"]!.GetValue<string>()));
        linux.ShouldContain($"--environment \"{_web.Name},{_api.Name}\"");
        linux.ShouldContain("--role \"web,worker\"");

        var subscription = Guid.NewGuid().ToString("N");
        var machineId = await RegisterAsInstallerAsync(ticket, "/api/machines/register/tentacle-polling", subscription, "AA01", $"{_web.Name},{_api.Name}", "web,worker");

        (await ScalarAsync($"SELECT environment_ids || '|' || roles || '|' || space_id FROM machine WHERE id = {machineId}")).ShouldBe($"[{_web.Id},{_api.Id}]|[\"web\",\"worker\"]|1");
        (await ScalarAsync($"SELECT user_id || ':' || COALESCE(api_key_id::text, '-') FROM event WHERE category = {IssuedCategory} AND references_json->>'TicketId' = '{ticketId}'")).ShouldBe($"{_ownerId}:{await AgentKeyIdAsync()}", "the issue is audited as the agent key that asked for it");
        (await ScalarAsync($"SELECT user_id || ':' || machine_id || ':' || (references_json->>'IssuedByApiKeyId') || ':' || (references_json->>'IssuedThrough') FROM event WHERE category = {EnrolledCategory} AND references_json->>'TicketId' = '{ticketId}'")).ShouldBe($"{_ownerId}:{machineId}:{await AgentKeyIdAsync()}:AiAgentKey", "the enrollment is audited as the ticket's creator, with the key and entry it was issued through");

        var anotherHost = await RegisterRawAsync(ticket, "/api/v2/machines/registrations/tentacle-polling", PollingBody(Guid.NewGuid().ToString("N"), "AA02", $"{_web.Name},{_api.Name}", "web,worker"));
        var sameHostAgain = await RegisterAsInstallerAsync(ticket, "/api/machines/register/tentacle-polling", subscription, "AA01", $"{_web.Name},{_api.Name}", "web,worker");

        anotherHost.Status.ShouldBe(HttpStatusCode.Conflict, anotherHost.Raw);
        anotherHost.Body!["errorKind"]!.GetValue<string>().ShouldBe("EnrollmentTicketUsed");
        var newCertificate = await RegisterRawAsync(ticket, "/api/v2/machines/registrations/tentacle-polling", PollingBody(subscription, "AA09", $"{_web.Name},{_api.Name}", "web,worker"));

        sameHostAgain.ShouldBe(machineId, "a container restarting registers again as the same target, which its ticket still allows");
        newCertificate.Status.ShouldBe(HttpStatusCode.Forbidden, newCertificate.Raw);
        newCertificate.Body!["msg"]!.GetValue<string>().ShouldContain("certificate thumbprint");
        (await ScalarAsync($"SELECT count(*)::text FROM machine WHERE environment_ids = '[{_web.Id},{_api.Id}]'")).ShouldBe("1");

        await AssertTicketNeverKeptAsync(ticket);
    }

    // The agent registers again on every start of its pod, with a new certificate under the subscription id the ticket binds, long after the
    // ticket expired: that is still its own target. Another agent with the same ticket is not.
    [Fact]
    public async Task AKubernetesAgent_ReRegistersWithItsTicket_OnEveryStart_EvenOnceItExpired_ButNoOtherAgentCan()
    {
        var issued = await PlanAndApplyAsync(new { kind = "KubernetesAgent", environmentIds = new[] { _web.Id }, roles = new[] { "k8s" }, @namespace = "apps", serverUrl = ServerUrl, serverCommsUrl = CommsUrl });
        var helm = CommandOf(issued, "kubernetes-agent-helm");
        var ticket = TicketOf(issued, "kubernetes-agent-helm");
        var subscription = Regex.Match(helm, "tentacle.subscriptionId=\"([0-9a-f]+)\"").Groups[1].Value;

        helm.ShouldContain($"--set tentacle.apiKey=\"{ticket}\"");
        helm.ShouldContain($"--set tentacle.environments=\"{{{_web.Name}}}\"");

        var first = await RegisterAsInstallerAsync(ticket, "/api/machines/register/kubernetes-agent", subscription, "BB01", _web.Name, "k8s");
        var restarted = await RegisterAsInstallerAsync(Expired(ticket), "/api/machines/register/kubernetes-agent", subscription, "BB02", _web.Name, "k8s");
        var otherAgent = await RegisterRawAsync(ticket, "/api/v2/machines/registrations/kubernetes-agent", PollingBody(Guid.NewGuid().ToString("N"), "BB03", _web.Name, "k8s"));

        restarted.ShouldBe(first);
        (await ScalarAsync($"SELECT endpoint::jsonb->>'Thumbprint' FROM machine WHERE id = {first}")).ShouldBe("BB02");
        (await ScalarAsync($"SELECT (references_json->>'PreviousThumbprint') || '>' || (references_json->>'Thumbprint') FROM event WHERE category = {ReEnrolledCategory} AND machine_id = {first}")).ShouldBe("BB01>BB02", "a new certificate under the ticket is audited");
        otherAgent.Status.ShouldBe(HttpStatusCode.Forbidden, otherAgent.Raw);
        otherAgent.Body!["errorKind"]!.GetValue<string>().ShouldBe("EnrollmentOutsideTicket");
        otherAgent.Body["msg"]!.GetValue<string>().ShouldContain("subscription id");

        var byAgent = await _agent.SendAsync(_fixture.Client, Credential.ApiKey, HttpMethod.Post, $"/api/v2/machines/enrollment-tickets/{issued["ticketId"]!.GetValue<string>()}/revocations", new { spaceId = 1 });
        var revoked = await _owner.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, $"/api/v2/machines/enrollment-tickets/{issued["ticketId"]!.GetValue<string>()}/revocations", new { spaceId = 1 });
        var afterRevocation = await RegisterRawAsync(ticket, "/api/v2/machines/registrations/kubernetes-agent", PollingBody(subscription, "BB04", _web.Name, "k8s"));

        byAgent.Status.ShouldBe((HttpStatusCode)428, $"revoking is High: an agent plans it: {byAgent.Raw}");
        revoked.Status.ShouldBe(HttpStatusCode.OK, revoked.Raw);
        revoked.Data!["machineId"]!.GetValue<int>().ShouldBe(first);
        afterRevocation.Status.ShouldBe(HttpStatusCode.Forbidden, afterRevocation.Raw);
        afterRevocation.Body!["errorKind"]!.GetValue<string>().ShouldBe("EnrollmentTicketRevoked");
    }

    // The target re-registers whatever became of its ticket's creator (disabled here) and of the bound environments' names (one renamed): its
    // ticket's own standing authorizes it, and it keeps the environments and roles it has.
    [Fact]
    public async Task ItsTarget_ReRegisters_AfterItsCreatorWasDisabled_AndAnEnvironmentRenamed_KeepingItsPlacement()
    {
        var bound = await CreateEnvironmentAsync("enroll-renamed");
        var ticket = TicketOf(await PlanAndApplyAsync(new { kind = "TentaclePolling", environmentIds = new[] { bound.Id }, roles = new[] { "web" }, serverUrl = ServerUrl, serverCommsUrl = CommsUrl }), "linux-binary");
        var subscription = Guid.NewGuid().ToString("N");
        var machineId = await RegisterAsInstallerAsync(ticket, "/api/machines/register/tentacle-polling", subscription, "GG01", bound.Name, "web");

        await ScalarAsync($"UPDATE user_account SET is_disabled = true WHERE id = {_ownerId}");
        await ScalarAsync($"UPDATE environment SET name = 'renamed-{Guid.NewGuid():N}' WHERE id = {bound.Id}");

        // Whatever it names now (its stale environment name, an environment and a role it was never bound to), it keeps what it has.
        var again = await RegisterAsInstallerAsync(ticket, "/api/machines/register/tentacle-polling", subscription, "GG01", $"{bound.Name},{_web.Name}", "web,admin");

        again.ShouldBe(machineId);
        (await ScalarAsync($"SELECT environment_ids || '|' || roles FROM machine WHERE id = {machineId}")).ShouldBe($"[{bound.Id}]|[\"web\"]");
    }

    [Fact]
    public async Task AListeningTentacle_IsEnrolled_AndASecondHostIsRefused()
    {
        var host = $"db-{Guid.NewGuid():N}.example";
        var issued = await PlanAndApplyAsync(new { kind = "TentacleListening", environmentIds = new[] { _api.Id }, roles = new[] { "db" }, name = $"listening-{Guid.NewGuid():N}", listeningHostName = host, operatingSystem = "Linux", serverUrl = ServerUrl });
        var ticket = TicketOf(issued, "linux-binary");
        var name = issued["name"]!.GetValue<string>();

        CommandOf(issued, "linux-binary").ShouldContain($"--listening-host \"{host}\"");
        issued["installCommands"]!.AsArray().ShouldAllBe(c => c!["operatingSystem"]!.GetValue<string>() == "Linux");

        var otherHost = await RegisterRawAsync(ticket, "/api/machines/register/tentacle-listening", ListeningBody(name, $"https://elsewhere-{Guid.NewGuid():N}.example:10933/", _api.Name, "db"));
        var enrolled = await RegisterRawAsync(ticket, "/api/machines/register/tentacle-listening", ListeningBody(name, $"https://{host}:10933/", _api.Name, "db"));
        var second = await RegisterRawAsync(ticket, "/api/machines/register/tentacle-listening", ListeningBody(name, $"https://{host}:10934/", _api.Name, "db"));

        otherHost.Code.ShouldBe(403, otherHost.Raw);
        otherHost.Body!["msg"]!.GetValue<string>().ShouldContain("listening host");
        enrolled.Code.ShouldBe(200, enrolled.Raw);
        (await ScalarAsync($"SELECT name FROM machine WHERE id = {enrolled.Data!["machineId"]!.GetValue<int>()}")).ShouldBe(name);
        second.Code.ShouldBe(409, second.Raw);
        second.Body!["errorKind"]!.GetValue<string>().ShouldBe("EnrollmentTicketUsed");
    }

    // ── Outside the ticket ─────────────────────────────────────────────────

    public static TheoryData<string, string> OutsideTheTicket => new()
    {
        { "an environment more", "environments" },
        { "an environment less", "environments" },
        { "other roles", "roles" },
        { "another name", "name" },
        { "another space", "space" },
        { "a machine policy", "machine policy" },
        { "another kind", "kind" }
    };

    [Theory]
    [MemberData(nameof(OutsideTheTicket))]
    public async Task ARegistration_OutsideItsTicket_IsRefused_AndLeavesTheTicketToTheRightOne(string change, string field)
    {
        var name = $"bound-{Guid.NewGuid():N}";
        var ticket = TicketOf(await PlanAndApplyAsync(new { kind = "TentaclePolling", environmentIds = new[] { _web.Id, _api.Id }, roles = new[] { "web" }, name, serverUrl = ServerUrl, serverCommsUrl = CommsUrl }), "linux-binary");
        var body = PollingBody(Guid.NewGuid().ToString("N"), "CC01", $"{_web.Name},{_api.Name}", "web", name);
        var route = "/api/v2/machines/registrations/tentacle-polling";

        switch (change)
        {
            case "an environment more": body["environments"] = $"{_web.Name},{_api.Name},{(await CreateEnvironmentAsync("enroll-extra")).Name}"; break;
            case "an environment less": body["environments"] = _web.Name; break;
            case "other roles": body["roles"] = "web,admin"; break;
            case "another name": body["machineName"] = $"other-{Guid.NewGuid():N}"; break;
            case "another space": body["spaceId"] = 2; break;
            case "a machine policy": body["machinePolicyId"] = 1; break;
            case "another kind": route = "/api/v2/machines/registrations/kubernetes-agent"; break;
        }

        var refused = await RegisterRawAsync(ticket, route, body);
        var right = await RegisterRawAsync(ticket, "/api/v2/machines/registrations/tentacle-polling", PollingBody(Guid.NewGuid().ToString("N"), "CC02", $"{_web.Name},{_api.Name}", "web", name));

        refused.Status.ShouldBe(HttpStatusCode.Forbidden, refused.Raw);

        // Another space is refused before the ticket is looked at (its issuer is no member there); the gate's own space check is unit-tested.
        if (change != "another space")
        {
            refused.Body!["errorKind"]!.GetValue<string>().ShouldBe("EnrollmentOutsideTicket");
            refused.Body["msg"]!.GetValue<string>().ShouldContain(field);
        }

        right.Status.ShouldBe(HttpStatusCode.OK, $"a refused registration never takes the ticket: {right.Raw}");
        (await ScalarAsync($"SELECT count(*)::text FROM machine WHERE name = '{name}'")).ShouldBe("1");
    }

    // A ticket that does not bind a subscription id must still never update a target someone else registered (it would take it over).
    [Fact]
    public async Task AFirstUse_CannotTakeOverATargetThatAlreadyExists()
    {
        var subscription = Guid.NewGuid().ToString("N");
        var existing = await _owner.SendAsync(_fixture.Client, Credential.ApiKey, HttpMethod.Post, "/api/machines/register/tentacle-polling", PollingBody(subscription, "DD01", _web.Name, "web"), spaceId: null);
        var ticket = TicketOf(await PlanAndApplyAsync(new { kind = "TentaclePolling", environmentIds = new[] { _web.Id }, roles = new[] { "web" }, serverUrl = ServerUrl, serverCommsUrl = CommsUrl }), "linux-binary");

        var takeover = await RegisterRawAsync(ticket, "/api/v2/machines/registrations/tentacle-polling", PollingBody(subscription, "EVIL", _web.Name, "web"));

        existing.Code.ShouldBe(200, $"the legacy path with a person's API key is unchanged: {existing.Raw}");
        takeover.Status.ShouldBe(HttpStatusCode.Forbidden, takeover.Raw);
        takeover.Body!["msg"]!.GetValue<string>().ShouldContain("target");
        (await ScalarAsync($"SELECT endpoint::jsonb->>'Thumbprint' FROM machine WHERE id = {existing.Data!["machineId"]!.GetValue<int>()}")).ShouldBe("DD01");
        (await ScalarAsync($"SELECT count(*)::text FROM target_enrollment_ticket_use WHERE ticket_id = '{Payload(ticket).Id}'")).ShouldBe("0", "the refused first use gave the ticket back");
    }

    [Fact]
    public async Task AnExpiredTicket_EnrollsNothing()
    {
        var ticket = TicketOf(await PlanAndApplyAsync(new { kind = "TentaclePolling", environmentIds = new[] { _web.Id }, roles = new[] { "web" }, serverUrl = ServerUrl, serverCommsUrl = CommsUrl }), "linux-binary");

        var refused = await RegisterRawAsync(Expired(ticket), "/api/v2/machines/registrations/tentacle-polling", PollingBody(Guid.NewGuid().ToString("N"), "EE01", _web.Name, "web"));
        var legacy = await RegisterRawAsync(Expired(ticket), "/api/machines/register/tentacle-polling", PollingBody(Guid.NewGuid().ToString("N"), "EE02", _web.Name, "web"));

        refused.Status.ShouldBe(HttpStatusCode.Gone, refused.Raw);
        refused.Body!["errorKind"]!.GetValue<string>().ShouldBe("EnrollmentTicketExpired");
        legacy.Code.ShouldBe(410, $"the legacy route answers in its envelope, which the Tentacle client reads: {legacy.Raw}");
    }

    // ── Nowhere else ───────────────────────────────────────────────────────

    // A valid, unused ticket in X-API-KEY authenticates nothing but the registrations a ticket can authorize.
    [Fact]
    public async Task AValidTicket_IsRefusedOnEveryOtherRoute()
    {
        var ticket = TicketOf(await PlanAndApplyAsync(new { kind = "TentaclePolling", environmentIds = new[] { _web.Id }, roles = new[] { "web" }, serverUrl = ServerUrl, serverCommsUrl = CommsUrl }), "linux-binary");
        var accepted = new List<string>();

        foreach (var endpoint in _fixture.ControllerEndpoints().Where(e => e.Metadata.GetMetadata<IAllowAnonymous>() == null && !EnrollableRoutes.Contains(Describe(e))))
        {
            using var request = new HttpRequestMessage(new HttpMethod(MethodOf(endpoint)), SamplePath(endpoint.RoutePattern)) { Content = new StringContent("{}", Encoding.UTF8, "application/json") };

            request.Headers.Add("X-API-KEY", ticket);

            using var response = await _fixture.Client.SendAsync(request);

            if (response.StatusCode != HttpStatusCode.Unauthorized) accepted.Add($"{Describe(endpoint)} → {(int)response.StatusCode}");
        }

        accepted.ShouldBeEmpty("a target enrollment ticket authenticated these routes");
        (await ScalarAsync($"SELECT count(*)::text FROM target_enrollment_ticket_use WHERE ticket_id = '{Payload(ticket).Id}'")).ShouldBe("0");
    }

    [Fact]
    public async Task OnlyTheRegistrationsATicketCanAuthorize_AcceptTheTicketScheme()
    {
        var accepting = new List<string>();

        foreach (var endpoint in _fixture.ControllerEndpoints())
        {
            var policy = await _fixture.ResolveEffectivePolicyAsync(endpoint);

            if (policy.AuthenticationSchemes.Contains(AuthenticationSchemeConstants.TargetEnrollmentTicketScheme)) accepting.Add(Describe(endpoint));
        }

        accepting.ShouldBe(EnrollableRoutes, ignoreOrder: true);
    }

    // ── Risk ───────────────────────────────────────────────────────────────

    [Fact]
    public async Task ATicket_IsHighRisk_NamingAProtectedEnvironmentAsAReason_AndAnAgentPlansIt()
    {
        var prod = await CreateEnvironmentAsync("enroll-prod");
        await _owner.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Put, $"/api/v2/environments/{prod.Id}/protection", new { isProtected = true });

        var plain = await PreviewAsync(new { kind = "TentaclePolling", environmentIds = new[] { _web.Id }, roles = new[] { "web" }, serverUrl = ServerUrl, serverCommsUrl = CommsUrl });
        var guarded = await PreviewAsync(new { kind = "TentaclePolling", environmentIds = new[] { prod.Id }, roles = new[] { "web" }, serverUrl = ServerUrl, serverCommsUrl = CommsUrl });
        var direct = await _agent.SendAsync(_fixture.Client, Credential.ApiKey, HttpMethod.Post, "/api/v2/machines/enrollment-tickets", new { spaceId = 1, kind = "TentaclePolling", environmentIds = new[] { _web.Id }, serverUrl = ServerUrl, serverCommsUrl = CommsUrl });

        plain.Data!["risk"]!.GetValue<int>().ShouldBe(High, plain.Raw);
        plain.Raw.ShouldNotContain("ProtectedEnvironment");
        guarded.Data!["risk"]!.GetValue<int>().ShouldBe(High, guarded.Raw);
        guarded.Raw.ShouldContain("ProtectedEnvironment");
        direct.Status.ShouldBe((HttpStatusCode)428, $"a High change from an agent goes through a confirmed plan: {direct.Raw}");
    }

    // ── Plan, apply, register ──────────────────────────────────────────────

    private Task<RoutingAnswer> PreviewAsync(object body) => _agent.SendAsync(_fixture.Client, Credential.ApiKey, HttpMethod.Post, Plans, new { operations = new object[] { new { @ref = "ticket", operationId = OperationId, body = WithSpace(body) } } });

    private async Task<JsonNode> PlanAndApplyAsync(object body)
    {
        var operations = new object[] { new { @ref = "ticket", operationId = OperationId, body = WithSpace(body) } };
        var plan = await _agent.SendAsync(_fixture.Client, Credential.ApiKey, HttpMethod.Post, Plans, new { operations });
        var token = plan.Data?["token"]?.GetValue<string>() ?? throw new InvalidOperationException($"no plan was issued: {plan.Raw}");

        var unconfirmed = await ApplyAsync(operations, token);

        unconfirmed.Body!["errorKind"]!.GetValue<string>().ShouldBe("ConfirmationRequired", "a ticket is High: a person confirms it");

        var applied = await ApplyAsync(operations, token, unconfirmed.Data!["planId"]!.GetValue<string>());

        applied.Status.ShouldBe(HttpStatusCode.OK, applied.Raw);

        return applied.Data!["operations"]![0]!["data"]!;
    }

    private static JsonObject WithSpace(object body)
    {
        var json = JsonSerializer.SerializeToNode(body)!.AsObject();

        json["spaceId"] = 1;

        return json;
    }

    private async Task<RoutingAnswer> ApplyAsync(object[] operations, string token, string confirmedPlanId = null)
    {
        var confirmationMethod = confirmedPlanId == null ? null : "harness-prompt";
        using var request = new HttpRequestMessage(HttpMethod.Post, ApplyPath) { Content = new StringContent(JsonSerializer.Serialize(new { operations, token, confirmedPlanId, confirmationMethod }), Encoding.UTF8, "application/json") };

        request.Headers.Add("X-API-KEY", _agent.ApiKey);
        request.Headers.Add("X-Space-Id", "1");

        using var response = await _fixture.Client.SendAsync(request);
        var raw = await response.Content.ReadAsStringAsync();

        return new RoutingAnswer(response.StatusCode, raw, string.IsNullOrEmpty(raw) ? null : JsonNode.Parse(raw), response.Headers);
    }

    private static string CommandOf(JsonNode issued, string id) => issued["installCommands"]!.AsArray().Single(c => c!["id"]!.GetValue<string>() == id)!["content"]!.GetValue<string>();

    // As a person or a shell would: the ticket is what the command passes where the bootstrap key used to go.
    private static string TicketOf(JsonNode issued, string commandId)
    {
        var ticket = TicketInCommand.Match(CommandOf(issued, commandId)).Value;

        ticket.ShouldBe(issued["ticket"]!.GetValue<string>());

        return ticket;
    }

    // The real registration client of the Tentacle and Kubernetes agent, sending what it sends, over the test server.
    private async Task<int> RegisterAsInstallerAsync(string ticket, string path, string subscriptionId, string thumbprint, string environments, string roles)
    {
        var settings = new TentacleSettings { ServerUrl = "http://localhost", ApiKey = ticket, SpaceId = 1, Roles = roles, Environments = environments, AgentVersion = "1.0.0" };
        var options = new TentacleRegistrationClientOptions { MaxRetries = 1, HttpMessageHandlerFactory = () => ((TestServer)_fixture.Services.GetRequiredService<IServer>()).CreateHandler() };

        var registered = await new TentacleRegistrationClient(settings, path, new Dictionary<string, string> { ["namespace"] = "apps" }, options).RegisterAsync(subscriptionId, thumbprint, CancellationToken.None);

        return registered.MachineId;
    }

    private async Task<RoutingAnswer> RegisterRawAsync(string ticket, string path, JsonObject body)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };

        request.Headers.Add("X-API-KEY", ticket);

        using var response = await _fixture.Client.SendAsync(request);
        var raw = await response.Content.ReadAsStringAsync();

        return new RoutingAnswer(response.StatusCode, raw, string.IsNullOrEmpty(raw) ? null : JsonNode.Parse(raw), response.Headers);
    }

    private static JsonObject PollingBody(string subscriptionId, string thumbprint, string environments, string roles, string machineName = null) => new()
    {
        ["machineName"] = machineName ?? $"tentacle-{subscriptionId[..8]}",
        ["thumbprint"] = thumbprint,
        ["subscriptionId"] = subscriptionId,
        ["spaceId"] = 1,
        ["roles"] = roles,
        ["environments"] = environments,
        ["agentVersion"] = "1.0.0"
    };

    private static JsonObject ListeningBody(string machineName, string uri, string environments, string roles) => new()
    {
        ["machineName"] = machineName,
        ["uri"] = uri,
        ["thumbprint"] = "FF01",
        ["spaceId"] = 1,
        ["roles"] = roles,
        ["environments"] = environments,
        ["agentVersion"] = "1.0.0"
    };

    // The same ticket, signed by the server, whose lifetime ended a minute ago.
    private string Expired(string ticket)
    {
        var codec = _fixture.Services.GetRequiredService<TargetEnrollmentTicketCodec>();
        var payload = codec.ReadSigned(ticket);

        return codec.Issue(new TargetEnrollmentTicketPayload { Id = payload.Id, UserId = payload.UserId, ApiKeyId = payload.ApiKeyId, Origin = payload.Origin, SpaceId = payload.SpaceId, Kind = payload.Kind, EnvironmentIds = payload.EnvironmentIds, Roles = payload.Roles, MachineName = payload.MachineName, SubscriptionId = payload.SubscriptionId, ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1).ToUnixTimeSeconds() });
    }

    private TargetEnrollmentTicketPayload Payload(string ticket) => _fixture.Services.GetRequiredService<TargetEnrollmentTicketCodec>().ReadSigned(ticket);

    private async Task AssertTicketNeverKeptAsync(string ticket)
    {
        foreach (var table in new[] { "event", "idempotency_record", "machine", "target_enrollment_ticket_use" })
            (await ScalarAsync($"SELECT count(*)::text FROM {table} t WHERE position('{ticket}' in t::text) > 0")).ShouldBe("0", $"the ticket was stored in {table}");

        _logs.Messages.Where(m => m.Contains(ticket, StringComparison.Ordinal)).ShouldBeEmpty("a captured log line holds the ticket");
        _logs.Messages.ShouldContain(m => m.Contains("CreateTargetEnrollmentTicketCommand", StringComparison.Ordinal), "no line of the ticket's own call was captured; check LoggerSpecification is still in the Mediator pipeline");
    }

    // ── Setup ──────────────────────────────────────────────────────────────

    private async Task<(int Id, string Name)> CreateEnvironmentAsync(string prefix)
    {
        var name = $"{prefix}-{Guid.NewGuid():N}";
        var created = await _owner.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, "/api/v2/environments", new { spaceId = 1, name, slug = name, sortOrder = 1 });

        return (created.Data!["environment"]!["id"]!.GetValue<int>(), name);
    }

    private async Task<string> CreateAgentKeyAsync(RoutingCaller owner)
    {
        var created = await owner.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, "/api/v2/users/me/api-keys", new { purpose = $"enrollment e2e {Guid.NewGuid():N}", kind = (int)ApiKeyKind.AiAgent });

        created.Status.ShouldBe(HttpStatusCode.OK, created.Raw);

        return created.Data!["apiKey"]!.GetValue<string>();
    }

    private Task<string> AgentKeyIdAsync() => ScalarAsync($"SELECT id::text FROM user_account_api_key WHERE key_hash = '{ApiKeyMaterial.Hash(_agent.ApiKey)}'");

    private Task<string> ScalarAsync(string sql) => _fixture.Run<SquidDbContext, string>(async db =>
    {
        await using var connection = new NpgsqlConnection(db.Database.GetConnectionString());
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);

        return (await command.ExecuteScalarAsync())?.ToString();
    });

    private static string MethodOf(Endpoint endpoint) => endpoint.Metadata.GetMetadata<HttpMethodMetadata>().HttpMethods.Single();

    private static string Describe(RouteEndpoint endpoint) => $"{MethodOf(endpoint)} {endpoint.RoutePattern.RawText}";

    private static string SamplePath(RoutePattern pattern) => "/" + string.Join("/", pattern.PathSegments.Select(s => string.Concat(s.Parts.Select(p => p switch
    {
        RoutePatternLiteralPart literal => literal.Content,
        RoutePatternSeparatorPart separator => separator.Content,
        RoutePatternParameterPart parameter => parameter.ParameterPolicies.Any(x => x.Content == "guid") ? Guid.Empty.ToString() : "1",
        _ => throw new NotSupportedException(p.GetType().Name)
    }))));
}
