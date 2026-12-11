using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Squid.Api.Mcp;

/// <summary>
/// The one MCP tool class: every row of the tool table is served by an instance of it. It lists the resolved <see cref="McpTool"/> and runs a
/// call through <see cref="IMcpToolInvoker"/> resolved from the HTTP request's own services (<c>HttpContext.RequestServices</c>, the scope MVC
/// uses), so the call sees the request's user, space header, agent call context and unit of work. It never touches a service itself. It tells
/// the invoker whether this request lets the server ask the client to confirm (MRTR with form elicitation), and passes on what the client
/// brought back when it was asked.
/// </summary>
public sealed class SquidMcpTool(string name, McpToolCatalog catalog) : McpServerTool
{
    public McpTool Tool => catalog.Find(name) ?? throw new InvalidOperationException($"No MCP tool is named {name}");

    public override Tool ProtocolTool => Tool.ProtocolTool;

    public override IReadOnlyList<object> Metadata => [];

    public override async ValueTask<CallToolResult> InvokeAsync(RequestContext<CallToolRequestParams> request, CancellationToken cancellationToken = default)
    {
        var invoker = RequestServicesOf(request).GetRequiredService<IMcpToolInvoker>();

        return await invoker.InvokeAsync(Tool, ToolRequestOf(request), cancellationToken).ConfigureAwait(false);
    }

    private static McpToolRequest ToolRequestOf(RequestContext<CallToolRequestParams> request) => new(request.Params?.Arguments, CanElicit(request.Server), request.Params?.RequestState, request.Params?.InputResponses, CanElicitUrl(request.Server));

    // Stateless, the server can only ask through MRTR, and only in a mode the client declared on this very request (form: a yes/no question).
    private static bool CanElicit(McpServer server) => server is { IsMrtrSupported: true, ClientCapabilities.Elicitation.Form: not null };

    // URL mode: the person is sent to a Squid page (a secret is only ever asked for this way, never in a form the client can read).
    private static bool CanElicitUrl(McpServer server) => server is { IsMrtrSupported: true, ClientCapabilities.Elicitation.Url: not null };

    private static IServiceProvider RequestServicesOf(RequestContext<CallToolRequestParams> request)
    {
        var context = request.Services?.GetService<IHttpContextAccessor>()?.HttpContext;

        return context?.RequestServices ?? throw new InvalidOperationException("An MCP tool call runs on the HTTP request it came in on; there is none");
    }
}
