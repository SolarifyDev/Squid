using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Squid.Core.Services.AiAgents;
using Squid.Core.Middlewares.SpaceScope;
using Squid.Message.Enums.AiAgents;

namespace Squid.Api.Assistant;

/// <summary>
/// The synthetic request an assistant tool runs on: no network, but everything identity is read from. Its user is the server-built principal, its entry
/// feature says every call through it is an <see cref="CallerOrigin.Assistant"/> call, its <c>X-Space-Id</c> is the call's space (so the space membership
/// check runs for it, as for a person's request), and its services are the call's own scope. When the call is made for a run, its id is a feature too (<see cref="IAssistantRunFeature"/>), so what the call records can say which run asked.
/// </summary>
public static class AssistantHttpContext
{
    public static HttpContext Create(ClaimsPrincipal principal, IServiceProvider services, int spaceId, Guid? runId = null, bool httpBound = false)
    {
        var context = new DefaultHttpContext { User = principal, RequestServices = services };

        context.Features.Set<IAiAgentEntryFeature>(new AiAgentEntryFeature(CallerOrigin.Assistant));
        if (runId is { } run) context.Features.Set<IAssistantRunFeature>(new AssistantRunFeature(run, httpBound));

        context.Request.Headers[SpaceScopeHeaders.SpaceId] = spaceId.ToString(System.Globalization.CultureInfo.InvariantCulture);

        return context;
    }
}
