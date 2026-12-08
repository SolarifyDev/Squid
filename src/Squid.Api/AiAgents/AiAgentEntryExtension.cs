using Squid.Core.Services.AiAgents;

namespace Squid.Api.AiAgents;

/// <summary>
/// Marks a request as an AI agent's when the endpoint routing matched carries <see cref="AiAgentEntryMetadata"/>. It must run after
/// <c>UseRouting</c> (which picks the endpoint) and before <c>UseAuthentication</c>, so everything after it, the agent gate and audit events
/// included, sees the origin. A request whose endpoint has no such metadata is left untouched.
/// </summary>
public static class AiAgentEntryExtension
{
    public static IApplicationBuilder UseAiAgentEntry(this IApplicationBuilder app) => app.Use((context, next) =>
    {
        MarkEntry(context);

        return next(context);
    });

    private static void MarkEntry(HttpContext context)
    {
        var entry = context.GetEndpoint()?.Metadata.GetMetadata<AiAgentEntryMetadata>();

        if (entry == null) return;

        context.Features.Set<IAiAgentEntryFeature>(new AiAgentEntryFeature(entry.Origin));
    }
}
