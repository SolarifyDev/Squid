using Squid.Message.Enums.AiAgents;
using Squid.Message.Enums.Events;

namespace Squid.Message.Models.Events;

/// <summary>
/// How the actor of the current request was authenticated, which API key it used (when it used one), which client sent the request,
/// and whether it came from an AI agent. Recorded on every audit event; outside an HTTP request it is <see cref="Server"/>.
/// </summary>
public sealed record RequestProvenance(EventIdentityEstablishedWith EstablishedWith, int? ApiKeyId, string UserAgent)
{
    public static readonly RequestProvenance Server = new(EventIdentityEstablishedWith.Server, null, null);

    public CallerOrigin Origin { get; init; }
}
