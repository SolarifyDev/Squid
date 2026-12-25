using System.Globalization;
using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;
using Squid.Api.Authentication.ApiKey;
using Squid.Core.Services.Machines.Enrollment;
using Squid.Core.Services.Machines.Exceptions;
using Squid.Message.Constants;
using Squid.Message.Models.Machines;

namespace Squid.Api.Authentication.EnrollmentTicket;

/// <summary>
/// Authenticates a target enrollment ticket sent in <c>X-API-KEY</c>, exactly where an installer sends the shared bootstrap key, as the user it was
/// issued to (or, once it enrolled its target, with its own standing: <see cref="TargetEnrollmentTicketCaller.ActsAsTicket"/>), and sets <see cref="ITargetEnrollmentTicketFeature"/> so the pipe holds the call to what the ticket authorizes. Only the agent
/// registration routes name this scheme (<see cref="AcceptsEnrollmentTicketAttribute"/>); it is never in the default or fallback policy, so a
/// ticket authenticates nothing else, and the identity is neither an API key's (no AI-agent kind: the gate decided when the ticket was issued)
/// nor a signed-in session. A value that is not shaped as a ticket is left to the other schemes.
/// </summary>
public sealed class TargetEnrollmentTicketAuthenticationHandler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder, ITargetEnrollmentTicketAuthenticator tickets) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string TicketIdClaim = "squid:enrollment_ticket_id";

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var ticket = Request.Headers[ApiKeyAuthenticationHandler.HeaderName].ToString();

        if (!TargetEnrollmentTicketCodec.LooksLikeTicket(ticket)) return AuthenticateResult.NoResult();

        try
        {
            var caller = await tickets.AuthenticateAsync(ticket, Context.RequestAborted).ConfigureAwait(false);

            Context.Features.Set<ITargetEnrollmentTicketFeature>(new TargetEnrollmentTicketFeature(caller));

            return AuthenticateResult.Success(new AuthenticationTicket(BuildPrincipal(caller), Scheme.Name));
        }
        catch (TargetEnrollmentTicketInvalidException ex)
        {
            return AuthenticateResult.Fail(ex);
        }
    }

    protected override async Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        var result = await HandleAuthenticateOnceSafeAsync().ConfigureAwait(false);

        if (result.Failure is TargetEnrollmentTicketInvalidException) Response.Headers.Append(HeaderNames.WWWAuthenticate, $"{Scheme.Name} error=\"invalid_token\"");

        await base.HandleChallengeAsync(properties).ConfigureAwait(false);
    }

    private static ClaimsPrincipal BuildPrincipal(TargetEnrollmentTicketCaller caller) => new(new ClaimsIdentity(
    [
        new Claim(ClaimTypes.NameIdentifier, caller.UserId.ToString(CultureInfo.InvariantCulture)),
        new Claim(ClaimTypes.Name, caller.UserName ?? string.Empty),
        new Claim(TicketIdClaim, caller.Ticket.Id)
    ], AuthenticationSchemeConstants.TargetEnrollmentTicketScheme));
}
