using System.Globalization;
using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Squid.Core.Services.AiAgents;
using Squid.Message.Constants;
using Squid.Message.Enums.Events;
using Squid.Message.Models.Events;

namespace Squid.Core.Services.Identity;

/// <summary>
/// The provenance of the current request, read by every audit-event writer. It sits beside <see cref="ICurrentUser"/> rather than on it,
/// so the many <see cref="ICurrentUser"/> implementations (background-job owners, tests) stay as they are and default to
/// <see cref="RequestProvenance.Server"/>.
/// </summary>
public interface IRequestProvenanceAccessor
{
    RequestProvenance Current { get; }
}

/// <summary>
/// Resolves provenance from the ambient <see cref="HttpContext"/> at the moment it is read. Without one (background jobs, the deployment
/// pipeline, startup) it is <see cref="RequestProvenance.Server"/>, and it never throws.
/// </summary>
public sealed class HttpRequestProvenanceAccessor : IRequestProvenanceAccessor
{
    private readonly IHttpContextAccessor _httpContextAccessor;

    public HttpRequestProvenanceAccessor(IHttpContextAccessor httpContextAccessor)
    {
        _httpContextAccessor = httpContextAccessor;
    }

    public RequestProvenance Current => Resolve(_httpContextAccessor?.HttpContext);

    public static RequestProvenance Resolve(HttpContext context)
    {
        if (context == null) return RequestProvenance.Server;

        var identity = ActorIdentity(context.User);

        return new RequestProvenance(EstablishedWith(identity), ApiKeyId(identity), UserAgentSanitizer.Sanitize(context.Request.Headers.UserAgent)) { Origin = HttpCallerOriginAccessor.Resolve(context) };
    }

    /// <summary>
    /// The principal's primary identity: the one <see cref="ApiUser"/> takes the actor from, so the event's user and its provenance always
    /// describe the same credential. When a JWT and an API key both authenticate, the authorization policy merges the later scheme (API key)
    /// in front, so both report the API key.
    /// </summary>
    private static ClaimsIdentity ActorIdentity(ClaimsPrincipal principal) => principal?.Identity is ClaimsIdentity { IsAuthenticated: true } identity ? identity : null;

    private static EventIdentityEstablishedWith EstablishedWith(ClaimsIdentity identity) => identity switch
    {
        null => EventIdentityEstablishedWith.Server,
        { AuthenticationType: AuthenticationSchemeConstants.ApiKeyAuthenticationScheme } => EventIdentityEstablishedWith.ApiKey,
        _ => EventIdentityEstablishedWith.SessionCookie
    };

    private static int? ApiKeyId(ClaimsIdentity identity)
    {
        if (identity is not { AuthenticationType: AuthenticationSchemeConstants.ApiKeyAuthenticationScheme }) return null;

        return int.TryParse(identity.FindFirst(SquidClaimTypes.ApiKeyId)?.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : null;
    }
}
