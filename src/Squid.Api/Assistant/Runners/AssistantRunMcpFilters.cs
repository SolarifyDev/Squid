using ModelContextProtocol.Server;
using Squid.Api.Authentication.AssistantRunner;
using Squid.Core.Services.Assistant.Runners;

namespace Squid.Api.Assistant.Runners;

/// <summary>
/// What makes <c>/mcp</c> serve a run token differently: a request that carries one lists only the tools the assistant may run, and its tool calls are made by <see cref="AssistantRunToolCalls"/> (the assistant's own executor) instead of the tool the SDK
/// would invoke. It decides by the identity the run-token scheme authenticated (the server's own record), never by anything in the request. Every other request passes through untouched.
/// </summary>
public static class AssistantRunMcpFilters
{
    public static IMcpServerBuilder WithAssistantRunFilters(this IMcpServerBuilder builder) => builder.WithRequestFilters(filters => filters.AddListToolsFilter(ListTools).AddCallToolFilter(CallTool));

    private static McpRequestHandler<ModelContextProtocol.Protocol.ListToolsRequestParams, ModelContextProtocol.Protocol.ListToolsResult> ListTools(McpRequestHandler<ModelContextProtocol.Protocol.ListToolsRequestParams, ModelContextProtocol.Protocol.ListToolsResult> next) => async (request, ct) =>
    {
        var result = await next(request, ct).ConfigureAwait(false);

        if (RunOf(request.Services) == null) return result;

        return new ModelContextProtocol.Protocol.ListToolsResult { Tools = request.Services.GetRequiredService<AssistantRunToolCalls>().AllowedOf(result.Tools), NextCursor = result.NextCursor };
    };

    private static McpRequestHandler<ModelContextProtocol.Protocol.CallToolRequestParams, ModelContextProtocol.Protocol.CallToolResult> CallTool(McpRequestHandler<ModelContextProtocol.Protocol.CallToolRequestParams, ModelContextProtocol.Protocol.CallToolResult> next) => async (request, ct) =>
    {
        if (RunOf(request.Services) is not { } run) return await next(request, ct).ConfigureAwait(false);

        return await request.Services.GetRequiredService<AssistantRunToolCalls>().CallAsync(run, request.Params?.Name, request.Params?.Arguments, ct).ConfigureAwait(false);
    };

    private static AssistantRunIdentity RunOf(IServiceProvider services) => AssistantRunnerClaims.RunOf(services?.GetService<IHttpContextAccessor>()?.HttpContext?.User);
}
