using Microsoft.AspNetCore.Routing;
using ModelContextProtocol.AspNetCore;
using ModelContextProtocol.Server;
using Squid.Api.Plans;
using Squid.Core.Services.AiAgents.Contract;
using Squid.Core.Settings.Mcp;
using Squid.Api.AiAgents;
using Squid.Message.Enums.AiAgents;

namespace Squid.Api.Mcp;

/// <summary>
/// The built-in MCP endpoint: <c>POST /mcp</c>, stateless Streamable HTTP (no session, so any pod answers any call), on the API's own
/// authentication (the default policy: JWT or API key; a missing or rejected credential gets the usual 401 challenge). Every call through it is
/// an AI-agent call (<see cref="AiAgentEntryMetadata"/> with <see cref="CallerOrigin.Mcp"/>), whatever key or JWT it carries, and a request
/// from an origin the CORS policy does not allow is refused. GET and DELETE answer 405.
/// </summary>
public static class McpEndpoint
{
    /// <summary>The endpoint's path. Installed plugins and harness configs point at it: changing it is a breaking change.</summary>
    public const string Path = "/mcp";

    public static IServiceCollection AddSquidMcp(this IServiceCollection services)
    {
        services.AddMcpServer().WithHttpTransport(ConfigureTransport);
        services.AddSingleton(sp => new McpToolCatalog(sp.GetRequiredService<CanonicalOperations>(), sp.GetRequiredService<IOperationCatalog>(), sp.GetRequiredService<McpSetting>(), McpTools.All));
        services.AddScoped<IMcpToolInvoker, McpToolInvoker>();

        foreach (var tool in McpTools.All) services.AddSingleton<McpServerTool>(sp => new SquidMcpTool(tool.Name, sp.GetRequiredService<McpToolCatalog>()));

        return services;
    }

    /// <summary>Stateless, set explicitly rather than taken from the SDK's default: a session would need sticky routing across pods.</summary>
    public static void ConfigureTransport(HttpServerTransportOptions options) => options.SessionMode = HttpServerSessionMode.Stateless;

    public static IEndpointConventionBuilder MapSquidMcp(this IEndpointRouteBuilder endpoints)
    {
        EnsureToolsResolve(endpoints.ServiceProvider);

        var group = endpoints.MapGroup(Path);

        group.MapMcp();
        group.MapMethods(string.Empty, [HttpMethods.Get, HttpMethods.Delete], MethodNotAllowed);

        group.RequireAuthorization().WithMetadata(new AiAgentEntryMetadata(CallerOrigin.Mcp)).ExcludeFromDescription();
        ((IEndpointConventionBuilder)group).Add(McpOriginCheck.Require);

        return group;
    }

    // Every tool resolves against the route table now, while the host starts: a broken row fails startup, not each call.
    private static void EnsureToolsResolve(IServiceProvider services) => _ = services.GetRequiredService<McpToolCatalog>().Tools.Count;

    // Stateless MCP has no stream to open (GET) and no session to end (DELETE).
    private static Task MethodNotAllowed(HttpContext context)
    {
        context.Response.Headers.Allow = HttpMethods.Post;
        context.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;

        return Task.CompletedTask;
    }
}
