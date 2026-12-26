using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Shouldly;
using Squid.Api.Mcp;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DataSeeding;
using Squid.Core.Services.LiveEvents;
using Squid.Core.Services.Machines.Upgrade;
using Squid.E2ETests.Infrastructure;
using Squid.E2ETests.Routing;
using Squid.Message.Enums.Account;
using Xunit;

namespace Squid.E2ETests.Mcp;

/// <summary>
/// Fidelity: medium (mock). An agent follows an agent upgrade with <c>squid_wait_upgrade</c> over the official ModelContextProtocol C# client against the production API host on real Kestrel, Postgres and Redis. What the machine
/// reports is put where a health check puts it, because a real upgrade needs a machine to replace its binary on (the Linux and Windows upgrade E2Es do that).
/// </summary>
[Trait("Category", "McpE2E")]
public class McpWaitUpgradeE2ETests : IClassFixture<KestrelApiHostE2EFixture<McpWaitUpgradeE2ETests>>, IAsyncLifetime
{
    private const string CurrentProtocol = "2026-07-28";
    private const string Policy = "/api/v2/spaces/agent-policy";

    private static readonly DateTimeOffset Previous = new(2026, 11, 1, 8, 0, 0, 123, TimeSpan.Zero);
    private static readonly DateTimeOffset This = new(2026, 12, 1, 8, 0, 0, TimeSpan.Zero);

    private readonly KestrelApiHostE2EFixture<McpWaitUpgradeE2ETests> _fixture;
    private readonly DeliveryApi _api;

    private string _agentKey;
    private DeliveryCaller _administrator;
    private int _machineId;

    public McpWaitUpgradeE2ETests(KestrelApiHostE2EFixture<McpWaitUpgradeE2ETests> fixture)
    {
        _fixture = fixture;
        _api = new DeliveryApi(fixture.Client);
    }

    public async Task InitializeAsync()
    {
        _agentKey = await CreateAgentKeyAsync((await RoutingTestUsers.CreateCallerAsync(_fixture, BuiltInRoles.SpaceOwner, [], 1)).Jwt);
        _administrator = await DeliverySeed.CreateCallerAsync(_fixture, BuiltInRoles.SystemAdministrator, null);
        _machineId = await SeedMachineAsync();

        await SetPolicyAsync(1);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    // As an agent does it: wait in slices with the values it was given, over the restart of the machine's agent, until it is told not to.
    [Fact]
    public async Task RepeatedWaits_FollowAnUpgradeToItsEnd_PastTheOneBefore()
    {
        await using var client = await ConnectAsync(_agentKey);
        await ReportAsync("SUCCESS", Previous, "Old step");
        var arguments = new { machineId = _machineId, afterStartedAt = Previous, waitSeconds = 1 };

        var nothing = await CallAsync(client, McpTools.WaitUpgrade, arguments);
        await ReportAsync("IN_PROGRESS", This, "Downloading");
        var running = await CallAsync(client, McpTools.WaitUpgrade, arguments);
        var waiting = CallAsync(client, McpTools.WaitUpgrade, new { machineId = _machineId, afterStartedAt = Previous, waitSeconds = 25 });
        await ReportAsync("ROLLED_BACK", This, "Downloading", "Restored the version before");
        var ended = await waiting.WaitAsync(TimeSpan.FromSeconds(15));

        Data(nothing)["state"]!.GetValue<string>().ShouldBe("NotReported", Text(nothing));
        Structured(nothing)["nextStep"]!.GetValue<string>().ShouldContain($"machineId {_machineId}, afterStartedAt {Previous:O}");
        Data(running)["state"]!.GetValue<string>().ShouldBe("Running");
        Data(running)["steps"]!.AsArray().ShouldHaveSingleItem()!["message"]!.GetValue<string>().ShouldBe("Downloading");
        Data(ended)["status"]!.GetValue<string>().ShouldBe("ROLLED_BACK");
        Structured(ended)["nextStep"]!.GetValue<string>().ShouldContain("The upgrade ended: ROLLED_BACK");
    }

    [Theory]
    [InlineData(CurrentProtocol)]
    [InlineData("2025-06-18")]
    public async Task AClientThatAsked_HearsHowTheUpgradeGoes_OnItsOneCall(string protocol)
    {
        await using var client = await ConnectAsync(_agentKey, protocol);
        await ReportAsync("IN_PROGRESS", This, "Downloading");
        var told = new Told();

        var waiting = client.CallToolAsync(McpTools.WaitUpgrade, new Dictionary<string, object> { ["machineId"] = _machineId, ["waitSeconds"] = 25 }, told).AsTask();
        await told.UntilAsync(1);
        await ReportAsync("SWAPPED", This, "Downloading", "Restarting");
        await told.UntilAsync(2);
        await ReportAsync("SUCCESS", This, "Downloading", "Restarting", "Upgraded");
        var ended = await waiting.WaitAsync(TimeSpan.FromSeconds(15));

        Data(ended)["status"]!.GetValue<string>().ShouldBe("SUCCESS", Text(ended));
        told.All.Select(n => n.Message).ShouldBe(["Upgrading the agent to 1.9.16: Downloading", "Upgrading the agent to 1.9.16: Restarting"]);
    }

    // An agent from before the upgrade timeline says nothing, or only a status without a start: a plain state, no error.
    [Fact]
    public async Task AnOldAgent_IsAPlainState()
    {
        await using var client = await ConnectAsync(_agentKey);

        var silent = await CallAsync(client, McpTools.WaitUpgrade, new { machineId = _machineId, waitSeconds = 1 });
        await ReportAsync("SUCCESS", null);
        var old = await CallAsync(client, McpTools.WaitUpgrade, new { machineId = _machineId, waitSeconds = 1 });

        Data(silent)["state"]!.GetValue<string>().ShouldBe("NotReported");
        Data(old)["state"]!.GetValue<string>().ShouldBe("Finished");
        Data(old)["steps"]!.AsArray().ShouldBeEmpty();
    }

    // Exactly who may read the upgrade may wait for it, and is refused in the same words before any waiting.
    [Theory]
    [InlineData("without a role")]
    [InlineData("of another space")]
    public async Task WhoMayNotReadTheUpgrade_MayNotWaitForIt(string who)
    {
        var caller = await RoutingTestUsers.CreateCallerAsync(_fixture, BuiltInRoles.SpaceOwner, [], who == "of another space" ? [2] : []);
        var clock = System.Diagnostics.Stopwatch.StartNew();

        var read = await caller.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, $"/api/v2/machines/{_machineId}/upgrade-status", spaceId: 1);
        var wait = await caller.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, $"/api/v2/machines/{_machineId}/upgrade-wait?waitSeconds=25", spaceId: 1);

        read.Status.ShouldNotBe(HttpStatusCode.OK, read.Raw);
        (wait.Status, wait.Code).ShouldBe((read.Status, read.Code), wait.Raw);
        clock.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task AWaitThatIsTooLong_IsRefused()
    {
        var reader = await RoutingTestUsers.CreateCallerAsync(_fixture, BuiltInRoles.SpaceOwner, [], 1);

        var refused = await reader.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, $"/api/v2/machines/{_machineId}/upgrade-wait?waitSeconds=26", spaceId: 1);

        refused.Status.ShouldBe(HttpStatusCode.BadRequest, refused.Raw);
    }

    private sealed class Told : IProgress<ProgressNotificationValue>
    {
        private readonly List<ProgressNotificationValue> _all = [];

        public List<ProgressNotificationValue> All
        {
            get { lock (_all) return _all.ToList(); }
        }

        public async Task UntilAsync(int count)
        {
            for (var i = 0; All.Count < count; i++)
            {
                if (i == 100) throw new TimeoutException($"heard {All.Count} of {count}: {string.Join(" | ", All.Select(n => n.Message))}");

                await Task.Delay(100);
            }
        }

        public void Report(ProgressNotificationValue value)
        {
            lock (_all) _all.Add(value);
        }
    }

    private async Task<McpClient> ConnectAsync(string apiKey, string protocol = CurrentProtocol)
    {
        var transport = new HttpClientTransport(new HttpClientTransportOptions { Endpoint = new Uri(_fixture.BaseAddress, McpEndpoint.Path), TransportMode = HttpTransportMode.StreamableHttp, AdditionalHeaders = new Dictionary<string, string> { ["X-API-KEY"] = apiKey, ["X-Space-Id"] = "1" } });

        return await McpClient.CreateAsync(transport, new McpClientOptions { ProtocolVersion = protocol });
    }

    private static async Task<CallToolResult> CallAsync(McpClient client, string tool, object arguments, bool expectError = false)
    {
        var given = JsonSerializer.Deserialize<Dictionary<string, object>>(JsonSerializer.Serialize(arguments));
        var result = await client.CallToolAsync(tool, given);

        result.IsError.GetValueOrDefault().ShouldBe(expectError, $"{tool}: {Text(result)}");

        return result;
    }

    private static JsonNode Data(CallToolResult result) => Structured(result)["data"]!;

    private static JsonNode Structured(CallToolResult result) => JsonNode.Parse(result.StructuredContent!.Value.GetRawText())!;

    private static string Text(CallToolResult result) => string.Join("\n", result.Content.OfType<TextContentBlock>().Select(c => c.Text));

    // ── Seeding ─────────────────────────────────────────────────────────────

    // As the health check of any server does.
    private async Task ReportAsync(string status, DateTimeOffset? startedAt, params string[] steps)
    {
        await _fixture.Run<IUpgradeTracePersistence>(traces => traces.SaveAsync(_machineId, new UpgradeTraceSnapshot { Status = new UpgradeStatusPayload { Status = status, StartedAt = startedAt, TargetVersion = "1.9.16" }, Events = steps.Select(step => new UpgradeEvent { Phase = "A", Kind = "step", Message = step }).ToList() }, CancellationToken.None));
        _fixture.Services.GetRequiredService<ILiveSignal>().Changed(LiveTopic.MachineUpgrade(_machineId));
    }

    private async Task<int> SeedMachineAsync()
    {
        var name = $"machine-{Guid.NewGuid():N}";
        var machine = new Machine { Name = name, Slug = name, Roles = "[]", EnvironmentIds = "[]", SpaceId = 1, Endpoint = JsonSerializer.Serialize(new { CommunicationStyle = "TentaclePolling", SubscriptionId = name, Thumbprint = "AA11BB22" }) };

        await _fixture.Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            await repository.InsertAsync(machine);
            await unitOfWork.SaveChangesAsync();
        });

        return machine.Id;
    }

    private async Task SetPolicyAsync(int access)
    {
        var set = await _api.SendAsync(_administrator, Credential.Jwt, null, HttpMethod.Put, Policy, new { spaceId = 1, agentAccess = access, mediumRiskMode = 1 });

        set.Status.ShouldBe(HttpStatusCode.OK, set.Raw);
    }

    private async Task<string> CreateAgentKeyAsync(string jwt)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v2/users/me/api-keys") { Content = new StringContent(JsonSerializer.Serialize(new { purpose = $"mcp wait e2e {Guid.NewGuid():N}", kind = (int)ApiKeyKind.AiAgent }), Encoding.UTF8, "application/json") };

        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt);

        using var response = await _fixture.Client.SendAsync(request);
        var raw = await response.Content.ReadAsStringAsync();

        response.StatusCode.ShouldBe(HttpStatusCode.OK, raw);

        return JsonNode.Parse(raw)!["data"]!["apiKey"]!.GetValue<string>();
    }
}
