using System.Security.Claims;
using System.Text.Json;
using Autofac;
using Autofac.Core;
using Autofac.Extensions.DependencyInjection;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using Squid.Api.Assistant.Exceptions;
using Squid.Api.Mcp;
using Squid.Core.Services.AiAgents;
using Squid.Core.Services.Assistant.Identity;
using Squid.Message.Models.Assistant;

namespace Squid.Api.Assistant;

/// <summary>
/// One assistant tool call, start to finish, with the state of that call alone: EnsureSpace → ResolveTool → EnsureAllowed → BindArguments → run on a
/// clean flow (the user's principal from a scope of its own → a fresh scope from the root → a synthetic request carrying the principal, set before the scope resolves anything → the invoker → ToResult). The synthetic request
/// is the ambient <c>HttpContext</c>, the one place every identity accessor reads, set only on a flow of its own: <c>HttpContextAccessor</c> clears
/// the holder it replaces, so setting it on the caller's flow would wipe the caller's own request, and a call that runs with none of the caller's
/// ambient state cannot borrow its identity either.
/// </summary>
public sealed class AssistantToolRun(AssistantToolCall call, ILifetimeScope scope, IHttpContextAccessor httpContextAccessor, McpToolCatalog catalog)
{
    private McpTool _tool;
    private Dictionary<string, JsonElement> _arguments;

    public async Task<AssistantToolResult> RunAsync(CancellationToken ct)
    {
        EnsureSpace();
        ResolveTool();
        EnsureAllowed();
        BindArguments();

        return await OnCleanFlow(() => RunAsAUserAsync(ct)).ConfigureAwait(false);
    }

    private void EnsureSpace()
    {
        if (call.SpaceId <= 0)
            throw new AssistantSpaceIdInvalidException(call.SpaceId);
    }

    private void ResolveTool() => _tool = catalog.Find(call.ToolName) ?? throw new AssistantToolUnknownException(call.ToolName);

    private void EnsureAllowed()
    {
        if (!AssistantToolAllowlist.Allows(_tool.Definition))
            throw new AssistantToolNotAllowedException(call.ToolName);
    }

    private void BindArguments() => _arguments = AssistantToolArguments.Of(call.ToolName, call.ArgumentsJson, call.SpaceId);

    private async Task<AssistantToolResult> RunAsAUserAsync(CancellationToken ct)
    {
        var principal = await BuildPrincipalAsync(ct).ConfigureAwait(false);

        await using var callScope = RootScope().BeginLifetimeScope();

        return await InvokeAsync(callScope, principal, ct).ConfigureAwait(false);
    }

    // In a scope of its own, thrown away: the current user is decided by the first thing a scope resolves that needs it, and a scope that resolved
    // anything before the request is ambient would keep the internal user for good.
    private async Task<ClaimsPrincipal> BuildPrincipalAsync(CancellationToken ct)
    {
        await using var lookupScope = RootScope().BeginLifetimeScope();

        return await lookupScope.Resolve<IAssistantPrincipalFactory>().BuildAsync(call.UserId, ct).ConfigureAwait(false);
    }

    // Never the scope of a request this was reached from: nothing a request resolved (its user, its unit of work) is shared with the call.
    private ILifetimeScope RootScope() => (scope as ISharingLifetimeScope)?.RootLifetimeScope ?? scope;

    private async Task<AssistantToolResult> InvokeAsync(ILifetimeScope callScope, ClaimsPrincipal principal, CancellationToken ct)
    {
        httpContextAccessor.HttpContext = AssistantHttpContext.Create(principal, new AutofacServiceProvider(callScope), call.SpaceId, call.RunId, call.HttpBound);

        try
        {
            if (call.OnProgress != null) callScope.Resolve<ICallProgress>().Listen(call.OnProgress);

            var result = await callScope.Resolve<IMcpToolInvoker>().InvokeAsync(_tool, new McpToolRequest(_arguments), ct).ConfigureAwait(false);

            return ToResult(result);
        }
        catch (McpProtocolException ex)
        {
            return new AssistantToolResult(ex.Message, true, null);
        }
        finally
        {
            httpContextAccessor.HttpContext = null;
        }
    }

    private static AssistantToolResult ToResult(CallToolResult result) => new(string.Join("\n", result.Content.OfType<TextContentBlock>().Select(b => b.Text)), result.IsError == true, result.StructuredContent?.GetRawText());

    // No ambient state of the caller flows in (a started task copies the caller's AsyncLocals unless flow is suppressed), and none of this one flows back.
    private static Task<AssistantToolResult> OnCleanFlow(Func<Task<AssistantToolResult>> work)
    {
        using (ExecutionContext.SuppressFlow()) return Task.Run(work);
    }
}
