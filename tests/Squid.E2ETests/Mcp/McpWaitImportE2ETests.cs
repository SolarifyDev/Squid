using Autofac;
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
using Squid.Core.Services.Identity;
using Squid.Core.Services.LiveEvents;
using Squid.Core.Services.OctopusImport;
using Squid.E2ETests.Infrastructure;
using Squid.E2ETests.Routing;
using Squid.Message.Enums.Account;
using Squid.Message.Enums.OctopusImport;
using Squid.Message.Models.OctopusImport;
using Xunit;

namespace Squid.E2ETests.Mcp;

/// <summary>
/// Fidelity: medium (mock). An agent follows an Octopus import with <c>squid_wait_import</c> over the official ModelContextProtocol C# client against the production API host on real Kestrel, Postgres and Redis. The session and its
/// progress are written by the production session service instead of by an import, which would need an Octopus server to read (OctopusImportRetryableConfirmationIntegrationTests waits for the real import).
/// </summary>
[Trait("Category", "McpE2E")]
public class McpWaitImportE2ETests : IClassFixture<KestrelApiHostE2EFixture<McpWaitImportE2ETests>>, IAsyncLifetime
{
    private const string CurrentProtocol = "2026-07-28";
    private const string Policy = "/api/v2/spaces/agent-policy";

    private readonly KestrelApiHostE2EFixture<McpWaitImportE2ETests> _fixture;
    private readonly DeliveryApi _api;
    private readonly Guid _attemptId = Guid.NewGuid();

    private string _agentKey;
    private string _ownerJwt;
    private DeliveryCaller _administrator;
    private int _ownerId;
    private Guid _sessionId;

    public McpWaitImportE2ETests(KestrelApiHostE2EFixture<McpWaitImportE2ETests> fixture)
    {
        _fixture = fixture;
        _api = new DeliveryApi(fixture.Client);
    }

    public async Task InitializeAsync()
    {
        var owner = await RoutingTestUsers.CreateCallerAsync(_fixture, BuiltInRoles.SpaceOwner, [], 1);

        _ownerId = (await owner.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, "/api/v2/users/me")).Data!["id"]!.GetValue<int>();
        _ownerJwt = owner.Jwt;
        _agentKey = await CreateAgentKeyAsync(owner.Jwt);
        _administrator = await DeliverySeed.CreateCallerAsync(_fixture, BuiltInRoles.SystemAdministrator, null);
        _sessionId = await SeedImportingAsync();

        await SetPolicyAsync(1);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    // Without a progress token: slices, each with how far it is, and the end at once.
    [Fact]
    public async Task RepeatedWaits_FollowAnImportToItsEnd()
    {
        await using var client = await ConnectAsync(_agentKey);
        await ProgressAsync(3);

        var running = await CallAsync(client, McpTools.WaitImport, new { sessionId = _sessionId, waitSeconds = 1 });
        var waiting = CallAsync(client, McpTools.WaitImport, new { sessionId = _sessionId, waitSeconds = 25 });
        await SettleAsync();
        var ended = await waiting.WaitAsync(TimeSpan.FromSeconds(15));

        Data(running)["state"]!.GetValue<string>().ShouldBe("Running", Text(running));
        Data(running)["itemsDone"]!.GetValue<int>().ShouldBe(3);
        Structured(running)["nextStep"]!.GetValue<string>().ShouldContain($"squid_wait_import again with sessionId {_sessionId}");
        Data(ended)["sessionState"]!.GetValue<string>().ShouldBe("Succeeded", Text(ended));
        Data(ended)["outcomes"]!["Created"]!.GetValue<int>().ShouldBe(1);
        Structured(ended)["nextStep"]!.GetValue<string>().ShouldContain("The import ended well");
    }

    [Theory]
    [InlineData(CurrentProtocol)]
    [InlineData("2025-06-18")]
    public async Task AClientThatAsked_HearsHowTheImportGoes_OnItsOneCall(string protocol)
    {
        await using var client = await ConnectAsync(_agentKey, protocol);
        await ProgressAsync(3);
        var told = new Told();

        var waiting = client.CallToolAsync(McpTools.WaitImport, new Dictionary<string, object> { ["sessionId"] = _sessionId, ["waitSeconds"] = 25 }, told).AsTask();
        await told.UntilAsync(1);
        await ProgressAsync(4);
        await told.UntilAsync(2);
        await SettleAsync();
        var ended = await waiting.WaitAsync(TimeSpan.FromSeconds(15));

        Data(ended)["state"]!.GetValue<string>().ShouldBe("Finished", Text(ended));
        told.All.Select(n => n.Message).ShouldBe(["Importing from Octopus: 3 of 9 items — Release 1.0 (Shop)", "Importing from Octopus: 4 of 9 items — Release 1.0 (Shop)"]);
    }

    // Exactly who may read the session may wait for it: its owner, in its space, with a role that reaches every project.
    [Theory]
    [InlineData("another owner")]
    [InlineData("without a role")]
    [InlineData("of another space")]
    [InlineData("of one project")]
    public async Task WhoMayNotReadTheSession_MayNotWaitForIt(string who)
    {
        int[] projects = who == "of one project" ? [(await PinnedProject.CreateAsync(_fixture, _ownerJwt, $"import-wait-{Guid.NewGuid():N}")).ProjectId] : [];
        int[] spaces = who switch { "without a role" => [], "of another space" => [2], _ => [1] };
        var caller = await RoutingTestUsers.CreateCallerAsync(_fixture, BuiltInRoles.SpaceOwner, projects, spaces);
        var clock = System.Diagnostics.Stopwatch.StartNew();

        var read = await caller.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, $"/api/v2/octopus-imports/{_sessionId}?spaceId=1", spaceId: 1);
        var wait = await caller.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, $"/api/v2/octopus-imports/{_sessionId}/wait?spaceId=1&waitSeconds=25", spaceId: 1);

        read.Status.ShouldNotBe(HttpStatusCode.OK, read.Raw);
        (wait.Status, wait.Code).ShouldBe((read.Status, read.Code), wait.Raw);
        clock.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task AWaitThatIsTooLong_IsRefused()
    {
        var reader = await RoutingTestUsers.CreateCallerAsync(_fixture, BuiltInRoles.SpaceOwner, [], 1);

        var refused = await reader.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, $"/api/v2/octopus-imports/{_sessionId}/wait?waitSeconds=26", spaceId: 1);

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

    private async Task<Guid> SeedImportingAsync()
    {
        var sessionId = Guid.NewGuid();
        var session = new OctopusImportSession { SessionId = sessionId, DestinationSpaceId = 1, OwnerUserId = _ownerId, State = OctopusImportSessionState.Importing.ToString(), SourceSummaryJson = "{}", DataVersion = Guid.NewGuid().ToByteArray(), ExpiresAt = DateTimeOffset.UtcNow.AddHours(1), LastStateChangedAt = DateTimeOffset.UtcNow, ConfirmationAttemptId = _attemptId, ImportHeartbeatAt = DateTimeOffset.UtcNow };

        await _fixture.Run<IOctopusImportSessionDataProvider>(sessions => sessions.AddSessionAsync(session));

        return sessionId;
    }

    private async Task ProgressAsync(int done)
    {
        var progress = new OctopusImportConfirmationProgressDto { AttemptId = _attemptId, Stage = OctopusImportConfirmationStage.Importing, ItemsDone = done, ItemsTotal = 9, Current = new OctopusImportConfirmationItemDto { Kind = "Release", Name = "1.0", ProjectName = "Shop" } };

        await _fixture.Run<IOctopusImportSessionDataProvider>(sessions => sessions.WriteConfirmationProgressAsync(_sessionId, _attemptId, OctopusImportSessionService.SerializeProgress(progress)));
        _fixture.Services.GetRequiredService<ILiveSignal>().Changed(LiveTopic.OctopusImport(_sessionId));
    }

    private async Task SettleAsync()
    {
        var result = new OctopusImportSessionResultDto { Resources = [new OctopusImportResourceResultDto { SourceName = "Shop", OutcomeState = OctopusImportResourceOutcomeState.Created }] };

        await _fixture.Run<IOctopusImportSessionService, OctopusImportSessionDto>(sessions => sessions.SettleConfirmationAsync(_sessionId, 1, _attemptId, OctopusImportSessionState.Succeeded, result), builder => builder.RegisterInstance<ICurrentUser>(new OctopusImportSessionOwner(_ownerId)));
        _fixture.Services.GetRequiredService<ILiveSignal>().Changed(LiveTopic.OctopusImport(_sessionId));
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
