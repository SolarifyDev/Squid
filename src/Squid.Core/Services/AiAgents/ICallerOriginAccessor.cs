using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Squid.Message.Constants;
using Squid.Message.Enums.Account;
using Squid.Message.Enums.AiAgents;

namespace Squid.Core.Services.AiAgents;

/// <summary>Whether the current call comes from an AI agent. Decided by the server from how the call came in, never from anything the caller declares.</summary>
public interface ICallerOriginAccessor
{
    CallerOrigin Current { get; }

    bool IsAiAgent { get; }

    /// <summary>
    /// Whether a person signed in interactively is calling: the primary identity is the one an interactive JWT sign-in produces (an allowlist: no other scheme qualifies), no API key of any kind authenticated the call
    /// as well, and it is not an AI-agent call. A service account never qualifies: it cannot sign in, so it never holds a JWT.
    /// </summary>
    bool IsInteractiveSession { get; }
}

/// <summary>
/// Resolves the origin from the ambient <see cref="HttpContext"/> at the moment it is read: the entry feature first, then the kind of the API key
/// that is the principal's primary identity (the one the actor is taken from), else <see cref="CallerOrigin.None"/>. Without an
/// <see cref="HttpContext"/> (background jobs, the deployment pipeline, startup) it is <see cref="CallerOrigin.None"/>, and it never throws.
/// </summary>
public sealed class HttpCallerOriginAccessor : ICallerOriginAccessor
{
    private readonly IHttpContextAccessor _httpContextAccessor;

    public HttpCallerOriginAccessor(IHttpContextAccessor httpContextAccessor)
    {
        _httpContextAccessor = httpContextAccessor;
    }

    public CallerOrigin Current => Resolve(_httpContextAccessor?.HttpContext);

    public bool IsAiAgent => Current != CallerOrigin.None;

    public bool IsInteractiveSession => IsInteractive(_httpContextAccessor?.HttpContext);

    public static CallerOrigin Resolve(HttpContext context)
    {
        if (context == null) return CallerOrigin.None;

        var entry = EntryOrigin(context);

        return entry != CallerOrigin.None ? entry : KeyOrigin(context.User);
    }

    public static bool IsInteractive(HttpContext context) => context?.User is { } principal && IsSession(principal.Identity as ClaimsIdentity) && !principal.Identities.Any(IsApiKey) && Resolve(context) == CallerOrigin.None;

    // An allowlist: only the identity an interactive JWT sign-in produces is a session. Any other scheme (a ticket, a delegation token, a future one) is not, until it is deliberately added here.
    private static bool IsSession(ClaimsIdentity identity) => identity is { IsAuthenticated: true, AuthenticationType: AuthenticationSchemeConstants.JwtSessionAuthenticationType };

    private static bool IsApiKey(ClaimsIdentity identity) => identity.AuthenticationType == AuthenticationSchemeConstants.ApiKeyAuthenticationScheme;

    private static CallerOrigin EntryOrigin(HttpContext context) => context.Features.Get<IAiAgentEntryFeature>()?.Origin ?? CallerOrigin.None;

    private static CallerOrigin KeyOrigin(ClaimsPrincipal principal) => IsAiAgentKey(principal?.Identity as ClaimsIdentity) ? CallerOrigin.AiAgentKey : CallerOrigin.None;

    private static bool IsAiAgentKey(ClaimsIdentity identity) => identity is { IsAuthenticated: true, AuthenticationType: AuthenticationSchemeConstants.ApiKeyAuthenticationScheme } && identity.HasClaim(SquidClaimTypes.ApiKeyKind, nameof(ApiKeyKind.AiAgent));
}
