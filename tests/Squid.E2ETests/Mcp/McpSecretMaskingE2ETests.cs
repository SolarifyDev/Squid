using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Squid.Core.Services.AiAgents.Contract;
using Squid.E2ETests.Infrastructure;
using Xunit;

namespace Squid.E2ETests.Mcp;

/// <summary>
/// MCP plans resolve operations from the canonical route catalog. API key creation must stay absent even when the same path allows GET.
/// </summary>
[Trait("Category", "McpE2E")]
public class McpSecretMaskingE2ETests : IClassFixture<KestrelApiHostE2EFixture<McpSecretMaskingE2ETests>>
{
    private readonly KestrelApiHostE2EFixture<McpSecretMaskingE2ETests> _fixture;

    public McpSecretMaskingE2ETests(KestrelApiHostE2EFixture<McpSecretMaskingE2ETests> fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public void ApiKeyCreation_IsAbsentFromTheHttpAndAgentOperationCatalogs()
    {
        var routes = _fixture.ControllerEndpoints()
            .Where(e => e.Metadata.GetMetadata<HttpMethodMetadata>()!.HttpMethods.Contains("POST"))
            .Select(e => e.RoutePattern.RawText).ToArray();
        var operations = _fixture.Services.GetRequiredService<IOperationCatalog>().Operations
            .Where(o => o.Operation.HttpMethod == "POST").Select(o => o.Operation.Path).ToArray();

        routes.ShouldNotContain("api/v2/users/me/api-keys");
        routes.ShouldNotContain("api/v2/users/{userId:int}/api-keys");
        operations.ShouldNotContain("/api/v2/users/me/api-keys");
        operations.ShouldNotContain("/api/v2/users/{userId}/api-keys");
    }
}
