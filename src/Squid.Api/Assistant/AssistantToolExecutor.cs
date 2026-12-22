using Autofac;
using Squid.Message.Models.Assistant;
using Squid.Api.Mcp;

namespace Squid.Api.Assistant;

/// <summary>
/// <see cref="IAssistantToolExecutor"/>: holds no state of a call, so one instance serves any number of calls at once; each call is its own
/// <see cref="AssistantToolRun"/> (its state is the call's alone, never shared with another user's call).
/// </summary>
public sealed class AssistantToolExecutor(ILifetimeScope scope, IHttpContextAccessor httpContextAccessor, McpToolCatalog catalog) : IAssistantToolExecutor
{
    public Task<AssistantToolResult> ExecuteAsync(AssistantToolCall call, CancellationToken ct) => new AssistantToolRun(call, scope, httpContextAccessor, catalog).RunAsync(ct);
}

public static class AssistantToolExecutorRegistration
{
    public static IServiceCollection AddSquidAssistantToolExecutor(this IServiceCollection services) => services.AddSingleton<IAssistantToolExecutor, AssistantToolExecutor>();
}
