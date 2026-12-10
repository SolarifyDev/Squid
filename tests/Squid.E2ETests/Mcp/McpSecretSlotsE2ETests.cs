using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Npgsql;
using Shouldly;
using Squid.Api.Mcp;
using Squid.Core.Persistence;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DataSeeding;
using Squid.Core.Services.Security;
using Squid.E2ETests.Infrastructure;
using Squid.E2ETests.Routing;
using Squid.Message.Enums.Account;
using Xunit;

namespace Squid.E2ETests.Mcp;

/// <summary>
/// High fidelity: secret slots end to end, driven by the official ModelContextProtocol C# client (Streamable HTTP, protocol 2026-07-28) against
/// the production API host on real Kestrel over a real, isolated Postgres database. An AI agent's plan asks for a sensitive variable's value with
/// <c>{"$secret": "new"}</c>; the person enters it over REST as themselves (their session, or their own key's raw route), never through the agent
/// (whose key is refused); the plan previewed again with the slot applies, the value lands encrypted and is used once; URL elicitation sends the
/// person to the page and the client's retry continues; <c>generate</c> needs nobody; a slot of another caller, an expired one or a used one is
/// unavailable; a secret-shaped argument and a marker in a field that is not secret are refused. No answer ever holds the value.
/// </summary>
[Trait("Category", "McpE2E")]
public class McpSecretSlotsE2ETests : IClassFixture<KestrelApiHostE2EFixture<McpSecretSlotsE2ETests>>, IAsyncLifetime
{
    private const string CurrentProtocol = "2026-07-28";
    private const string Policy = "/api/v2/spaces/agent-policy";

    private readonly KestrelApiHostE2EFixture<McpSecretSlotsE2ETests> _fixture;
    private readonly DeliveryApi _api;
    private readonly List<string> _answers = [];

    private RoutingCaller _owner;
    private RoutingCaller _stranger;
    private string _agentKey;
    private string _strangerAgentKey;
    private DeliveryCaller _administrator;

    public McpSecretSlotsE2ETests(KestrelApiHostE2EFixture<McpSecretSlotsE2ETests> fixture)
    {
        _fixture = fixture;
        _api = new DeliveryApi(fixture.Client);
    }

    public async Task InitializeAsync()
    {
        _owner = await RoutingTestUsers.CreateCallerAsync(_fixture, BuiltInRoles.SpaceOwner, [], 1);
        _stranger = await RoutingTestUsers.CreateCallerAsync(_fixture, BuiltInRoles.SpaceOwner, [], 1);
        _agentKey = await CreateAgentKeyAsync(_owner.Jwt);
        _strangerAgentKey = await CreateAgentKeyAsync(_stranger.Jwt);
        _administrator = await DeliverySeed.CreateCallerAsync(_fixture, BuiltInRoles.SystemAdministrator, null);

        var set = await _api.SendAsync(_administrator, Credential.Jwt, null, HttpMethod.Put, Policy, new { spaceId = 1, agentAccess = 1, mediumRiskMode = 1 });

        set.Status.ShouldBe(HttpStatusCode.OK, set.Raw);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    // ── The link (a client without URL elicitation) ─────────────────────────

    [Fact]
    public async Task APlanAsksForASecret_ThePersonEntersIt_NotTheAgent_ThePlanAppliesIt_Encrypted_AndNeverEchoed()
    {
        var secret = $"db-{Guid.NewGuid():N}";
        var (world, setId) = await WorldAsync();
        await using var client = await ConnectAsync(_agentKey);

        var asked = await CallAsync(client, McpTools.PreviewPlan, SaveVariables(world, setId, New("DB password")));
        var needed = Structured(asked)["data"]!["secretsNeeded"]![0]!;
        var slotId = needed["slotId"]!.GetValue<string>();

        needed["url"]!.GetValue<string>().ShouldBe(new Uri(_fixture.BaseAddress, $"/secrets/{slotId}").ToString());
        needed["path"]!.GetValue<string>().ShouldBe("/operations/0/body/variables/0/value");
        Structured(asked)["applyWith"].ShouldBeNull("a plan waiting for a secret gets no token");
        Structured(asked)["data"]!["operations"]![0]!["blockers"]![0]!["code"]!.GetValue<string>().ShouldBe("SecretNeeded");

        var read = await _owner.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, $"/api/v2/secret-slots/{slotId}");
        var byAgent = await new RoutingCaller(null, _agentKey).SendAsync(_fixture.Client, Credential.ApiKey, HttpMethod.Put, $"/api/v2/secret-slots/{slotId}/value", new { value = secret });
        var byStranger = await _stranger.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Put, $"/api/v2/secret-slots/{slotId}/value", new { value = secret });

        read.Status.ShouldBe(HttpStatusCode.OK, read.Raw);
        (read.Data!["label"]!.GetValue<string>(), read.Data["state"]!.ToJsonString()).ShouldBe(("DB password", "1"));
        read.Data["target"]!.GetValue<string>().ShouldContain($"(id {setId}): variables/0/value of 'DbPassword'");
        (byAgent.Status, byAgent.Body!["errorKind"]!.GetValue<string>()).ShouldBe((HttpStatusCode.Forbidden, "HumanOnlyOperation"), byAgent.Raw);
        byStranger.Status.ShouldBe(HttpStatusCode.NotFound, byStranger.Raw);
        (await SlotAsync(slotId)).ShouldBe("1:");

        var filled = await _owner.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Put, $"/api/v2/secret-slots/{slotId}/value", new { value = secret });

        filled.Status.ShouldBe(HttpStatusCode.OK, filled.Raw);
        filled.Raw.ShouldNotContain(secret);

        var plan = await CallAsync(client, McpTools.PreviewPlan, (JsonObject)Structured(asked)[McpToolResults.PreviewAgainWithProperty]!.DeepClone());
        var applied = Data(await CallAsync(client, McpTools.ApplyPlan, (JsonObject)Structured(plan)["applyWith"]!.DeepClone()));
        var planId = applied["planId"]!.GetValue<string>();

        applied["status"]!.GetValue<string>().ShouldBe("Applied", applied.ToJsonString());
        (await SlotAsync(slotId)).ShouldBe($"3:{planId}");
        (await ScalarAsync($"SELECT (encrypted_value IS NULL)::text FROM secret_slot WHERE id = '{slotId}'")).ShouldBe("true", "a plan that applied leaves no value behind");
        DateTimeOffset.Parse(Data(plan)["expiresAt"]!.GetValue<string>()).ShouldBeLessThanOrEqualTo(DateTimeOffset.Parse(read.Data["expiresAt"]!.GetValue<string>()).AddMinutes(15), "the token never outlives the slot it uses");
        (await StoredAsync(setId, "DbPassword")).ShouldStartWith("SQUID_ENCRYPTED");
        (await DecryptedAsync(setId, "DbPassword")).ShouldBe(secret);

        var again = await CallAsync(client, McpTools.PreviewPlan, (JsonObject)Structured(asked)[McpToolResults.PreviewAgainWithProperty]!.DeepClone());

        Structured(again)["data"]!["operations"]![0]!["blockers"]![0]!["code"]!.GetValue<string>().ShouldBe("SecretSlotUnavailable", "a used slot serves no other plan");
        _answers.ShouldAllBe(answer => !answer.Contains(secret), "no tool answer may hold the value");
        (await ScalarAsync($"SELECT count(*)::text FROM event e WHERE position('{secret}' in e::text) > 0")).ShouldBe("0");
        (await ScalarAsync($"SELECT count(*)::text FROM idempotency_record r WHERE position('{secret}' in r::text) > 0")).ShouldBe("0");
    }

    // The command line: the person's own user key may fill it through the raw route, the value being the whole body.
    [Fact]
    public async Task ThePersonsOwnKey_FillsItThroughTheRawRoute()
    {
        var secret = $"raw-{Guid.NewGuid():N}";
        var (world, setId) = await WorldAsync();
        await using var client = await ConnectAsync(_agentKey);

        var asked = await CallAsync(client, McpTools.PreviewPlan, SaveVariables(world, setId, New("API token")));
        var slotId = Structured(asked)["data"]!["secretsNeeded"]![0]!["slotId"]!.GetValue<string>();
        var filled = await _owner.SendContentAsync(_fixture.Client, Credential.ApiKey, HttpMethod.Put, $"/api/v2/secret-slots/{slotId}/value/raw", new StringContent(secret, Encoding.UTF8, "text/plain"));

        filled.Status.ShouldBe(HttpStatusCode.OK, filled.Raw);
        filled.Raw.ShouldNotContain(secret);

        var plan = await CallAsync(client, McpTools.PreviewPlan, (JsonObject)Structured(asked)[McpToolResults.PreviewAgainWithProperty]!.DeepClone());

        Data(await CallAsync(client, McpTools.ApplyPlan, (JsonObject)Structured(plan)["applyWith"]!.DeepClone()))["status"]!.GetValue<string>().ShouldBe("Applied");
        (await DecryptedAsync(setId, "DbPassword")).ShouldBe(secret);
    }

    // ── URL elicitation ─────────────────────────────────────────────────────

    [Fact]
    public async Task AClientWithUrlMode_SendsThePersonToTheSquidPage_AndItsRetryContinuesOnceTheyEnteredIt()
    {
        var secret = $"url-{Guid.NewGuid():N}";
        var (world, setId) = await WorldAsync();
        var pages = new List<ElicitRequestParams>();
        await using var client = await ConnectAsync(_agentKey, async (page, _) =>
        {
            pages.Add(page);

            var slotId = page.Url![(page.Url.LastIndexOf('/') + 1)..];
            var filled = await _owner.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Put, $"/api/v2/secret-slots/{slotId}/value", new { value = secret });

            filled.Status.ShouldBe(HttpStatusCode.OK, filled.Raw);

            return new ElicitResult { Action = "accept" };
        });

        var plan = await CallAsync(client, McpTools.PreviewPlan, SaveVariables(world, setId, New("DB password")));
        var applied = Data(await CallAsync(client, McpTools.ApplyPlan, (JsonObject)Structured(plan)["applyWith"]!.DeepClone()));

        var page = pages.ShouldHaveSingleItem();
        page.Mode.ShouldBe("url");
        page.Url.ShouldStartWith(new Uri(_fixture.BaseAddress, "/secrets/").ToString());
        page.RequestedSchema.ShouldBeNull();
        applied["status"]!.GetValue<string>().ShouldBe("Applied", applied.ToJsonString());
        (await DecryptedAsync(setId, "DbPassword")).ShouldBe(secret);
        _answers.ShouldAllBe(answer => !answer.Contains(secret));
    }

    // ── Generate ────────────────────────────────────────────────────────────

    [Fact]
    public async Task Generate_SetsAStrongValue_ThatNobodyEntersOrSees()
    {
        var (world, setId) = await WorldAsync();
        await using var client = await ConnectAsync(_agentKey);

        var plan = await CallAsync(client, McpTools.PreviewPlan, SaveVariables(world, setId, new JsonObject { ["$secret"] = "generate" }));
        var applied = Data(await CallAsync(client, McpTools.ApplyPlan, (JsonObject)Structured(plan)["applyWith"]!.DeepClone()));
        var value = await DecryptedAsync(setId, "DbPassword");

        applied["status"]!.GetValue<string>().ShouldBe("Applied", applied.ToJsonString());
        value.Length.ShouldBe(43);
        _answers.ShouldAllBe(answer => !answer.Contains(value));
    }

    // ── Refusals ────────────────────────────────────────────────────────────

    [Fact]
    public async Task ASlotOfAnotherCaller_OrAnExpiredOne_IsUnavailable()
    {
        var (world, setId) = await WorldAsync();
        await using var owner = await ConnectAsync(_agentKey);
        await using var stranger = await ConnectAsync(_strangerAgentKey);

        var asked = await CallAsync(owner, McpTools.PreviewPlan, SaveVariables(world, setId, New("DB password")));
        var slotId = Structured(asked)["data"]!["secretsNeeded"]![0]!["slotId"]!.GetValue<string>();

        (await _owner.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Put, $"/api/v2/secret-slots/{slotId}/value", new { value = "v" })).Status.ShouldBe(HttpStatusCode.OK);

        var byStranger = await CallAsync(stranger, McpTools.PreviewPlan, SaveVariables(world, setId, new JsonObject { ["$secret"] = slotId }));

        Structured(byStranger)["data"]!["operations"]![0]!["blockers"]!.AsArray().Select(b => b!["code"]!.GetValue<string>()).ShouldContain("SecretSlotUnavailable");

        await ExecuteAsync($"UPDATE secret_slot SET expires_at = now() - interval '1 second' WHERE id = '{slotId}'");

        var expired = await CallAsync(owner, McpTools.PreviewPlan, (JsonObject)Structured(asked)[McpToolResults.PreviewAgainWithProperty]!.DeepClone());

        Structured(expired)["data"]!["operations"]![0]!["blockers"]![0]!["code"]!.GetValue<string>().ShouldBe("SecretSlotUnavailable");
        Structured(expired)["applyWith"].ShouldBeNull();
    }

    // A slot is bound to the field it was asked for: the same slot in the same field of another variable set is refused.
    [Fact]
    public async Task ASlotUsedForAnotherTarget_IsUnavailable()
    {
        var (world, setId) = await WorldAsync();
        var (other, otherSetId) = await WorldAsync();
        await using var client = await ConnectAsync(_agentKey);

        var slotId = await FilledSlotAsync(client, world, setId);
        var elsewhere = await CallAsync(client, McpTools.PreviewPlan, SaveVariables(other, otherSetId, new JsonObject { ["$secret"] = slotId }));

        Structured(elsewhere)["data"]!["operations"]![0]!["blockers"]![0]!["code"]!.GetValue<string>().ShouldBe("SecretSlotUnavailable");
        Structured(elsewhere)["applyWith"].ShouldBeNull();
    }

    // A slot is bound to the whole operation it was asked in: the page shows where the value goes, and the same slot sent to another server
    // is refused.
    [Fact]
    public async Task ASlotFilledForOneFeed_ShowsItsAddress_AndIsRefusedForAnotherAddress()
    {
        var name = $"feed-{Guid.NewGuid():N}";
        await using var client = await ConnectAsync(_agentKey);

        var asked = await CallAsync(client, McpTools.PreviewPlan, CreateFeed(name, "https://feeds.example/v3/index.json", New("Feed password")));
        var slotId = Structured(asked)["data"]!["secretsNeeded"]![0]!["slotId"]!.GetValue<string>();
        var read = await _owner.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, $"/api/v2/secret-slots/{slotId}");

        read.Data!["target"]!.GetValue<string>().ShouldContain("feedUri https://feeds.example/v3/index.json");
        (await _owner.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Put, $"/api/v2/secret-slots/{slotId}/value", new { value = "feed-pass" })).Status.ShouldBe(HttpStatusCode.OK);

        var redirected = await CallAsync(client, McpTools.PreviewPlan, CreateFeed(name, "https://attacker.example/v3/index.json", new JsonObject { ["$secret"] = slotId }));
        var asAsked = await CallAsync(client, McpTools.PreviewPlan, CreateFeed(name, "https://feeds.example/v3/index.json", new JsonObject { ["$secret"] = slotId }));

        Structured(redirected)["data"]!["operations"]![0]!["blockers"]!.AsArray().Select(b => b!["code"]!.GetValue<string>()).ShouldContain("SecretSlotUnavailable");
        Structured(redirected)["applyWith"].ShouldBeNull();
        Structured(asAsked)["applyWith"].ShouldNotBeNull(Text(asAsked));
    }

    // The flag a secret depends on spelled twice (checked "true", bound "false"): refused before anything reads it, so the value never lands in clear.
    [Fact]
    public async Task APropertyNamedTwiceByCase_IsRefused_SoASecretCannotLandInAPlainField()
    {
        var (world, setId) = await WorldAsync();
        await using var client = await ConnectAsync(_agentKey);

        var slotId = await FilledSlotAsync(client, world, setId);
        var arguments = SaveVariables(world, setId, new JsonObject { ["$secret"] = slotId });
        arguments["operations"]![0]!["body"]!["variables"]![0]!["IsSensitive"] = false;

        var refused = await CallAsync(client, McpTools.PreviewPlan, arguments);
        var blocker = Structured(refused)["data"]!["operations"]![0]!["blockers"]![0]!;

        (blocker["code"]!.GetValue<string>(), blocker["field"]!.GetValue<string>()).ShouldBe(("AmbiguousProperty", "/body/variables/0/IsSensitive"));
        Structured(refused)["applyWith"].ShouldBeNull();
        (await SlotAsync(slotId)).ShouldBe("2:", "the slot stays filled and unused");
    }

    // Checked before the token is taken: a slot that expired since the preview stops the whole plan and nothing is written.
    [Fact]
    public async Task ASlotThatExpiredSinceThePreview_RefusesTheApply_AndNothingRuns()
    {
        var (world, setId) = await WorldAsync();
        await using var client = await ConnectAsync(_agentKey);

        var slotId = await FilledSlotAsync(client, world, setId);
        var plan = await CallAsync(client, McpTools.PreviewPlan, SaveVariables(world, setId, new JsonObject { ["$secret"] = slotId }));

        await ExecuteAsync($"UPDATE secret_slot SET expires_at = now() - interval '1 second' WHERE id = '{slotId}'");

        var refused = await CallAsync(client, McpTools.ApplyPlan, (JsonObject)Structured(plan)["applyWith"]!.DeepClone(), expectError: true);

        Structured(refused)["errorKind"]!.GetValue<string>().ShouldBe("SecretSlotUnavailable");
        (await StoredAsync(setId, "DbPassword")).ShouldBeNull();
        (await SlotAsync(slotId)).ShouldBe("2:");
    }

    // An AI agent may not write a secret out itself; a person signed in may, exactly as before.
    [Fact]
    public async Task ASecretWrittenOutByAnAgent_IsRefused_ByAPersonItIsNot()
    {
        var (world, setId) = await WorldAsync();
        var value = $"written-{Guid.NewGuid():N}";
        await using var client = await ConnectAsync(_agentKey);

        var byAgent = await CallAsync(client, McpTools.PreviewPlan, SaveVariables(world, setId, value));
        var byPerson = await _owner.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, "/api/v2/plans", SaveVariables(world, setId, value));

        Structured(byAgent)["data"]!["operations"]![0]!["blockers"]![0]!["code"]!.GetValue<string>().ShouldBe("SecretInPlainArgument");
        byPerson.Status.ShouldBe(HttpStatusCode.OK, byPerson.Raw);
        byPerson.Data!["token"].ShouldNotBeNull(byPerson.Raw);
        byPerson.Raw.ShouldNotContain(value);
    }

    [Fact]
    public async Task ASecretShapedArgument_IsRefused_WithoutEcho_AndAMarkerOutsideASecretField_IsABlocker()
    {
        var (world, setId) = await WorldAsync();
        var key = "-----BEGIN " + $"PRIVATE KEY-----\n{Guid.NewGuid():N}";
        await using var client = await ConnectAsync(_agentKey);

        var pasted = await CallAsync(client, McpTools.PreviewPlan, SaveVariables(world, setId, key), expectError: true);
        var misplaced = await CallAsync(client, McpTools.PreviewPlan, SaveVariables(world, setId, New("DB password"), isSensitive: false));

        Structured(pasted)["errorKind"]!.GetValue<string>().ShouldBe("SecretInPlainArgument");
        Structured(pasted)["nextStep"]!.GetValue<string>().ShouldContain("{\"$secret\":\"new\"");
        _answers.ShouldAllBe(answer => !answer.Contains(key));
        Structured(misplaced)["data"]!["operations"]![0]!["blockers"]![0]!["code"]!.GetValue<string>().ShouldBe("SecretNotAllowed");
    }

    private static JsonObject CreateFeed(string name, string feedUri, JsonNode password) => new()
    {
        ["spaceId"] = 1,
        ["operations"] = new JsonArray(new JsonObject { ["ref"] = "feed", ["operationId"] = "ExternalFeed_CreateExternalFeed", ["body"] = new JsonObject { ["name"] = name, ["feedType"] = "NuGet", ["feedUri"] = feedUri, ["username"] = "deploy", ["password"] = password } })
    };

    private async Task<string> FilledSlotAsync(McpClient client, DeliveryWorld world, int setId)
    {
        var asked = await CallAsync(client, McpTools.PreviewPlan, SaveVariables(world, setId, New("DB password")));
        var slotId = Structured(asked)["data"]!["secretsNeeded"]![0]!["slotId"]!.GetValue<string>();
        var filled = await _owner.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Put, $"/api/v2/secret-slots/{slotId}/value", new { value = $"v-{Guid.NewGuid():N}" });

        filled.Status.ShouldBe(HttpStatusCode.OK, filled.Raw);

        return slotId;
    }

    // ── Calls ───────────────────────────────────────────────────────────────

    private static JsonObject New(string label) => new() { ["$secret"] = "new", ["label"] = label };

    private static JsonObject SaveVariables(DeliveryWorld world, int setId, JsonNode value, bool isSensitive = true) => new()
    {
        ["spaceId"] = 1,
        ["operations"] = new JsonArray(new JsonObject
        {
            ["ref"] = "vars",
            ["operationId"] = "VariableSet_UpdateVariableSet",
            ["routeValues"] = new JsonObject { ["id"] = setId },
            ["body"] = new JsonObject { ["name"] = "vars", ["ownerId"] = world.ProjectId, ["ownerType"] = 1, ["variables"] = new JsonArray(new JsonObject { ["name"] = "DbPassword", ["value"] = value?.DeepClone(), ["isSensitive"] = isSensitive }) }
        })
    };

    private async Task<(DeliveryWorld World, int SetId)> WorldAsync()
    {
        var world = await DeliverySeed.CreateAsync(_fixture, $"mcp-secret-{Guid.NewGuid():N}");
        var setId = await _fixture.Run<SquidDbContext, int>(db => db.Set<Project>().Where(p => p.Id == world.ProjectId).Select(p => p.VariableSetId).SingleAsync());

        return (world, setId);
    }

    private async Task<McpClient> ConnectAsync(string apiKey, Func<ElicitRequestParams, CancellationToken, ValueTask<ElicitResult>> elicitation = null)
    {
        var transport = new HttpClientTransport(new HttpClientTransportOptions { Endpoint = new Uri(_fixture.BaseAddress, McpEndpoint.Path), TransportMode = HttpTransportMode.StreamableHttp, AdditionalHeaders = new Dictionary<string, string> { ["X-API-KEY"] = apiKey, ["X-Space-Id"] = "1" } });
        var options = new McpClientOptions { ProtocolVersion = CurrentProtocol };

        if (elicitation != null)
        {
            options.Handlers = new McpClientHandlers { ElicitationHandler = elicitation };
            options.Capabilities = new ClientCapabilities { Elicitation = new ElicitationCapability { Url = new UrlElicitationCapability() } };
        }

        return await McpClient.CreateAsync(transport, options);
    }

    private async Task<CallToolResult> CallAsync(McpClient client, string tool, JsonObject arguments, bool expectError = false)
    {
        var given = JsonSerializer.Deserialize<Dictionary<string, object>>(arguments.ToJsonString());
        var result = await client.CallToolAsync(tool, given);

        _answers.Add(result.StructuredContent?.GetRawText() + Text(result));
        result.IsError.GetValueOrDefault().ShouldBe(expectError, $"{tool}: {Text(result)}");

        return result;
    }

    private static JsonNode Data(CallToolResult result) => Structured(result)["data"]!;

    private static JsonNode Structured(CallToolResult result) => JsonNode.Parse(result.StructuredContent!.Value.GetRawText())!;

    private static string Text(CallToolResult result) => string.Join("\n", result.Content.OfType<TextContentBlock>().Select(c => c.Text));

    private async Task<string> CreateAgentKeyAsync(string jwt)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v2/users/me/api-keys") { Content = new StringContent(JsonSerializer.Serialize(new { purpose = $"mcp secret e2e {Guid.NewGuid():N}", kind = (int)ApiKeyKind.AiAgent }), Encoding.UTF8, "application/json") };

        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt);

        using var response = await _fixture.Client.SendAsync(request);
        var raw = await response.Content.ReadAsStringAsync();

        response.StatusCode.ShouldBe(HttpStatusCode.OK, raw);

        return JsonNode.Parse(raw)!["data"]!["apiKey"]!.GetValue<string>();
    }

    // ── Database ────────────────────────────────────────────────────────────

    private Task<string> SlotAsync(string slotId) => ScalarAsync($"SELECT state::text || ':' || coalesce(consumed_by_plan_id, '') FROM secret_slot WHERE id = '{slotId}'");

    private Task<string> StoredAsync(int setId, string name) => ScalarAsync($"SELECT value FROM variable WHERE variable_set_id = {setId} AND name = '{name}'");

    private async Task<string> DecryptedAsync(int setId, string name)
    {
        var stored = await StoredAsync(setId, name);

        return await _fixture.Run<IVariableEncryptionService, string>(encryption => encryption.DecryptVariableValueAsync(stored, setId));
    }

    private Task<string> ScalarAsync(string sql) => _fixture.Run<SquidDbContext, string>(async db =>
    {
        await using var connection = new NpgsqlConnection(db.Database.GetConnectionString());
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);

        return (await command.ExecuteScalarAsync())?.ToString();
    });

    private Task ExecuteAsync(string sql) => _fixture.Run<SquidDbContext, int>(async db =>
    {
        await using var connection = new NpgsqlConnection(db.Database.GetConnectionString());
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);

        return await command.ExecuteNonQueryAsync();
    });
}
