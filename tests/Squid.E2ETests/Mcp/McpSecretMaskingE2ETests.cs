using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Npgsql;
using Shouldly;
using Squid.Api.Mcp;
using Squid.Core.Persistence;
using Squid.Core.Services.DataSeeding;
using Squid.Core.Services.Security;
using Squid.Core.Services.Teams;
using Squid.E2ETests.Authentication;
using Squid.E2ETests.Infrastructure;
using Squid.Message.Enums.Account;
using Xunit;

namespace Squid.E2ETests.Mcp;

/// <summary>
/// High fidelity: an MCP tool result never carries a secret, driven by the official ModelContextProtocol C# client (Streamable HTTP, protocol
/// 2026-07-28) against the production API host on real Kestrel over a real, isolated Postgres database. An agent mints an API key through a
/// confirmed plan over MCP: the plan token reaches it (it applies with it), the key does not; the result carries the link where the person,
/// signed in, views the key once. No tool answer ever holds the key.
/// </summary>
[Trait("Category", "McpE2E")]
public class McpSecretMaskingE2ETests : IClassFixture<KestrelApiHostE2EFixture<McpSecretMaskingE2ETests>>
{
    private const string CurrentProtocol = "2026-07-28";
    private const string Password = "123456";

    private readonly KestrelApiHostE2EFixture<McpSecretMaskingE2ETests> _fixture;
    private readonly List<string> _answers = [];

    public McpSecretMaskingE2ETests(KestrelApiHostE2EFixture<McpSecretMaskingE2ETests> fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task AKeyMintedOverMcp_IsMaskedInTheResult_AndThePersonRevealsIt_Once()
    {
        var (userId, jwt) = await CreateAdministratorAsync();
        var agentKey = await AgentKeyAsync(jwt);
        await using var client = await ConnectAsync(agentKey);

        var plan = await CallAsync(client, McpTools.PreviewPlan, new JsonObject { ["spaceId"] = 1, ["operations"] = new JsonArray(new JsonObject { ["ref"] = "mint", ["operationId"] = await OperationIdAsync(), ["routeValues"] = new JsonObject { ["userId"] = userId }, ["body"] = new JsonObject { ["purpose"] = $"mcp masking {Guid.NewGuid():N}" } }) });
        var applyWith = (JsonObject)Structured(plan)["applyWith"]!;
        var unconfirmed = await CallAsync(client, McpTools.ApplyPlan, applyWith.DeepClone(), expectError: true);

        applyWith["token"]!.GetValue<string>().ShouldNotBe(EndpointSecretFields.MaskedValue, "the plan token is delivered to the agent");

        var confirmed = (JsonObject)applyWith.DeepClone();
        confirmed["confirmedPlanId"] = Structured(unconfirmed)["data"]!["planId"]!.GetValue<string>();

        var minted = Structured(await CallAsync(client, McpTools.ApplyPlan, confirmed))["data"]!["operations"]![0]!["data"]!;
        var link = minted["revealUrl"]!.GetValue<string>();

        minted["apiKey"]!.GetValue<string>().ShouldBe(EndpointSecretFields.MaskedValue);
        link.ShouldStartWith("/secrets/", customMessage: "no external URL is configured here, so the link is the page's path");

        var revealed = await SendAsync(HttpMethod.Post, $"/api/v2/secret-slots/{link[(link.LastIndexOf('/') + 1)..]}/reveal", jwt);
        var raw = revealed.Body["data"]!["value"]!.GetValue<string>();

        revealed.Status.ShouldBe(HttpStatusCode.OK, revealed.Raw);
        raw.ShouldNotBe(EndpointSecretFields.MaskedValue);
        _answers.ShouldAllBe(answer => !answer.Contains(raw), "no tool answer may hold the key");
        (await ScalarAsync($"SELECT count(*)::text FROM idempotency_record r WHERE position('{raw}' in r::text) > 0")).ShouldBe("0");
    }

    // ── Calls ───────────────────────────────────────────────────────────────

    private sealed record Sent(HttpStatusCode Status, JsonNode Body, string Raw);

    private async Task<McpClient> ConnectAsync(string apiKey)
    {
        var transport = new HttpClientTransport(new HttpClientTransportOptions { Endpoint = new Uri(_fixture.BaseAddress, McpEndpoint.Path), TransportMode = HttpTransportMode.StreamableHttp, AdditionalHeaders = new Dictionary<string, string> { ["X-API-KEY"] = apiKey, ["X-Space-Id"] = "1" } });

        return await McpClient.CreateAsync(transport, new McpClientOptions { ProtocolVersion = CurrentProtocol });
    }

    private async Task<CallToolResult> CallAsync(McpClient client, string tool, JsonNode arguments, bool expectError = false)
    {
        var result = await client.CallToolAsync(tool, JsonSerializer.Deserialize<Dictionary<string, object>>(arguments.ToJsonString()));

        _answers.Add(JsonSerializer.Serialize(result));
        result.IsError.GetValueOrDefault().ShouldBe(expectError, $"{tool}: {string.Join("\n", result.Content.OfType<TextContentBlock>().Select(c => c.Text))}");

        return result;
    }

    private static JsonNode Structured(CallToolResult result) => JsonNode.Parse(result.StructuredContent!.Value.GetRawText())!;

    private async Task<string> OperationIdAsync()
    {
        var document = Squid.E2ETests.OpenApi.OpenApiHttp.Parse(await Squid.E2ETests.OpenApi.OpenApiHttp.ReadDocumentJsonAsync(_fixture, Squid.Api.OpenApi.OpenApiDocuments.Canonical)).Document;

        return document.Paths["/api/v2/users/{userId}/api-keys"].Operations[Microsoft.OpenApi.Models.OperationType.Post].OperationId;
    }

    private async Task<Sent> SendAsync(HttpMethod method, string path, string jwt, JsonObject body = null)
    {
        using var response = await _fixture.Client.SendAsync(new ApiCall(method, path) { Jwt = jwt, Body = body }.ToRequest());
        var raw = await response.Content.ReadAsStringAsync();

        return new Sent(response.StatusCode, JsonNode.Parse(raw), raw);
    }

    private async Task<string> AgentKeyAsync(string jwt)
    {
        var created = await SendAsync(HttpMethod.Post, "/api/v2/users/me/api-keys", jwt, new JsonObject { ["purpose"] = $"mcp masking e2e {Guid.NewGuid():N}", ["kind"] = (int)ApiKeyKind.AiAgent });

        created.Status.ShouldBe(HttpStatusCode.OK, created.Raw);

        return created.Body["data"]!["apiKey"]!.GetValue<string>();
    }

    /// <summary>A fresh user in the seeded administrators team (Space Owner of the default space), with a JWT.</summary>
    private async Task<(int UserId, string Jwt)> CreateAdministratorAsync()
    {
        var userName = $"mcp-masking-{Guid.NewGuid():N}";
        var user = await _fixture.CreateUserAsync(userName, Password);

        await _fixture.Run<ITeamDataProvider>(async teams => await teams.AddMemberAsync(new Squid.Core.Persistence.Entities.Account.TeamMember { TeamId = (await teams.GetAllBySpaceAsync(0)).Single(t => t.Name == BuiltInTeamNames.Administrators).Id, UserId = user.UserAccount.Id }));

        return (user.UserAccount.Id, (await _fixture.LoginAsync(userName, Password)).AccessToken);
    }

    private Task<string> ScalarAsync(string sql) => _fixture.Run<SquidDbContext, string>(async db =>
    {
        await using var connection = new NpgsqlConnection(db.Database.GetConnectionString());
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);

        return (await command.ExecuteScalarAsync())?.ToString();
    });
}
