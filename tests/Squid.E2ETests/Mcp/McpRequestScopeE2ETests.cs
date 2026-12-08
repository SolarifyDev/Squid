using System.Net;
using System.Text.Json.Nodes;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Shouldly;
using Squid.Api.Mcp;
using Squid.Core.Services.DataSeeding;
using Squid.E2ETests.Infrastructure;
using Squid.E2ETests.Routing;
using Xunit;

namespace Squid.E2ETests.Mcp;

/// <summary>
/// Integration of the tool invoker with the request it runs on: the official MCP client over the in-process TestServer host (real Postgres,
/// the production pipeline). A tool resolves its invoker from the HTTP request's own services, so it sees that request's user and its
/// <c>X-Space-Id</c> header exactly as the REST route for the same message does; only the origin differs (every /mcp call is an agent call).
/// Also shows the SDK's Streamable HTTP client works over a TestServer.
/// </summary>
[Trait("Category", "McpE2E")]
public class McpRequestScopeE2ETests : IClassFixture<ApiHostE2EFixture<McpRequestScopeE2ETests>>, IAsyncLifetime
{
    private readonly ApiHostE2EFixture<McpRequestScopeE2ETests> _fixture;

    private RoutingCaller _owner;

    public McpRequestScopeE2ETests(ApiHostE2EFixture<McpRequestScopeE2ETests> fixture)
    {
        _fixture = fixture;
    }

    public async Task InitializeAsync() => _owner = await RoutingTestUsers.CreateCallerAsync(_fixture, BuiltInRoles.SpaceOwner, [], 1);

    public Task DisposeAsync() => Task.CompletedTask;

    [Theory]
    [InlineData(1)]
    [InlineData(null)]
    public async Task TheTool_SeesTheRequestsUserAndSpaceHeader_AsRestDoes(int? spaceHeader)
    {
        var rest = await _owner.SendAsync(_fixture.Client, Credential.ApiKey, HttpMethod.Get, "/api/v2/agents/context", spaceId: spaceHeader);

        await using var client = await ConnectAsync(spaceHeader);

        var result = await client.CallToolAsync(McpTools.GetContext);
        var mcp = JsonNode.Parse(result.StructuredContent!.Value.GetRawText())!["data"]!;

        rest.Status.ShouldBe(HttpStatusCode.OK, rest.Raw);
        result.IsError.GetValueOrDefault().ShouldBeFalse();
        mcp["caller"]!["userId"]!.GetValue<int>().ShouldBe(rest.Data!["caller"]!["userId"]!.GetValue<int>());
        mcp["caller"]!["apiKeyId"]!.GetValue<int>().ShouldBe(rest.Data["caller"]!["apiKeyId"]!.GetValue<int>());
        ((int?)mcp["defaultSpaceId"]?.GetValue<int>()).ShouldBe(spaceHeader);
        mcp["caller"]!["origin"]!.GetValue<string>().ShouldBe("Mcp");
        rest.Data["caller"]!["origin"]!.GetValue<int>().ShouldBe(0);
    }

    [Fact]
    public async Task AListTool_IsNarrowedToTheCallersSpaceAsOnRest()
    {
        var rest = await _owner.SendAsync(_fixture.Client, Credential.ApiKey, HttpMethod.Get, "/api/v2/environments?take=500");

        await using var client = await ConnectAsync(1);

        var result = await client.CallToolAsync(McpTools.ListEnvironments, new Dictionary<string, object> { ["take"] = 500 });
        var mcp = JsonNode.Parse(result.StructuredContent!.Value.GetRawText())!["data"]!;

        mcp["totalCount"]!.GetValue<int>().ShouldBe(rest.Data!["totalCount"]!.GetValue<int>());
        mcp["items"]!.AsArray().Select(e => e!["id"]!.GetValue<int>()).ShouldBe(rest.Data["items"]!.AsArray().Select(e => e!["id"]!.GetValue<int>()));
    }

    private async Task<McpClient> ConnectAsync(int? spaceHeader)
    {
        var headers = new Dictionary<string, string> { ["X-API-KEY"] = _owner.ApiKey };

        if (spaceHeader != null) headers["X-Space-Id"] = spaceHeader.ToString();

        var transport = new HttpClientTransport(new HttpClientTransportOptions { Endpoint = new Uri(_fixture.Client.BaseAddress!, McpEndpoint.Path), TransportMode = HttpTransportMode.StreamableHttp, AdditionalHeaders = headers }, _fixture.Client, null, false);

        return await McpClient.CreateAsync(transport);
    }
}
