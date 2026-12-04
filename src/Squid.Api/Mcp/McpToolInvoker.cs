using System.Reflection;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using Squid.Api.Errors;
using Squid.Api.Mcp.Exceptions;
using Squid.Core.Services.AiAgents;
using Squid.Core.Services.Plans;
using Squid.Core.Settings.Mcp;
using Squid.Message.Contracts;
using Squid.Message.Models.Plans;
using Squid.Message.Response;

namespace Squid.Api.Mcp;

/// <summary>
/// <see cref="IMcpToolInvoker"/> over the request's own scope: the operation binder (the one binding rule of canonical routes), the agent call
/// context and the Mediator. Each call is one flat pipeline: BindArguments → BuildMessage → EnsureKind → AssignSpace → Submit → Dispatch →
/// ToToolResult. The message is declared submitted (with no credentials: a read carries none), so the AI-agent gate checks it as a top-level
/// call, and it runs through the same pipe as REST (authorization, space scope, validation, the gate). Any failure becomes an <c>isError</c>
/// result; a malformed call is a protocol error and is left to the SDK.
/// </summary>
public sealed class McpToolInvoker(IMediator mediator, IAgentCallContext callContext, IOperationBinder binder, McpToolCatalog catalog, McpSetting setting) : IMcpToolInvoker
{
    private McpToolCall _ctx;

    public async Task<CallToolResult> InvokeAsync(McpTool tool, IDictionary<string, JsonElement> arguments, CancellationToken ct)
    {
        try
        {
            _ctx = new McpToolCall(tool, arguments);

            BindArguments();
            BuildMessage();
            EnsureKind();
            AssignSpace();
            Submit();
            await DispatchAsync(ct).ConfigureAwait(false);

            return ToToolResult();
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not McpProtocolException)
        {
            return ToErrorResult(ex);
        }
    }

    private void BindArguments() => _ctx.Arguments = McpArguments.Bind(_ctx.Tool, _ctx.Given, setting, catalog.MessageTypeOf);

    private void BuildMessage() => _ctx.Bound = binder.Bind(_ctx.Arguments.Operation);

    // A tool sends only the kind of call it is declared for: squid_call_read never sends a change, whatever operation it is named.
    private void EnsureKind()
    {
        if (AgentRiskPolicy.KindWhenSent(_ctx.Bound.Message.GetType()) != _ctx.Tool.Definition.Kind)
            throw new OperationChangesStateException(_ctx.Tool.Definition.Name, _ctx.Arguments.Operation.OperationId);
    }

    // The spaceId argument is the message's SpaceId, exactly as a REST body's spaceId: membership and same-space checks run on it in the pipe.
    private void AssignSpace()
    {
        if (_ctx.Arguments.SpaceId is not { } spaceId || _ctx.Bound.Message is not ISpaceScoped) return;

        var property = _ctx.Bound.Message.GetType().GetProperty(nameof(ISpaceScoped.SpaceId), BindingFlags.Public | BindingFlags.Instance);

        if (property is { CanWrite: true }) property.SetValue(_ctx.Bound.Message, spaceId);
    }

    private void Submit() => callContext.Submit(_ctx.Bound.Message);

    private async Task DispatchAsync(CancellationToken ct)
    {
        try
        {
            _ctx.Response = (SquidResponse)await MediatorDispatch.SendAsync(mediator, _ctx.Bound.Message, _ctx.Bound.ResponseType, ct).ConfigureAwait(false);
        }
        finally
        {
            callContext.Exit(_ctx.Bound.Message);
        }
    }

    private CallToolResult ToToolResult() => McpToolResults.Success(_ctx.Response, setting.MaxResultChars);

    private CallToolResult ToErrorResult(Exception exception)
    {
        LogFailure(exception);

        return McpToolResults.Error(exception);
    }

    // A server failure is an error, as on REST; a refusal the agent can act on (403, 404, validation) is a warning.
    private void LogFailure(Exception exception)
    {
        var tool = _ctx?.Tool.Definition.Name;

        if ((int)SquidErrorResponses.StatusFor(exception) >= 500) Log.Error(exception, "MCP tool {Tool} failed", tool);
        else Log.Warning("MCP tool {Tool} refused: {Message}", tool, exception.Message);
    }

    private sealed class McpToolCall(McpTool tool, IDictionary<string, JsonElement> given)
    {
        public McpTool Tool { get; } = tool;

        public IDictionary<string, JsonElement> Given { get; } = given;

        public McpBoundArguments Arguments { get; set; }

        public BoundOperation Bound { get; set; }

        public SquidResponse Response { get; set; }
    }
}
