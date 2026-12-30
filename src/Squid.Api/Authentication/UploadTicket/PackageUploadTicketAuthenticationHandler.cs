using System.Globalization;
using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;
using Squid.Api.Errors;
using Squid.Api.PackageUploads;
using Squid.Core.Services.Packages.BuiltIn.Exceptions;
using Squid.Core.Services.Packages.BuiltIn.Uploads;
using Squid.Message.Constants;
using Squid.Message.Models.BuiltInPackages;

namespace Squid.Api.Authentication.UploadTicket;

/// <summary>
/// Authenticates the one-time ticket in the package upload URL (route value <see cref="RouteValue"/>) as the caller it was issued to, while that
/// caller could still call (<see cref="IPackageUploadTicketAuthenticator"/>). Only the package upload endpoint names this scheme; it is never in
/// the default or fallback policy, so a ticket authorizes nothing else, and the identity is neither an API key's (no AI-agent kind: the gate
/// decided when the ticket was issued) nor a signed-in session. A ticket that does not authenticate is answered 401 with the error envelope.
/// </summary>
public sealed class PackageUploadTicketAuthenticationHandler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder, IPackageUploadTicketAuthenticator tickets) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string RouteValue = "ticket";

    /// <summary>The space the ticket is for, read by the upload endpoint into the command it sends (which checks it against the ticket again).</summary>
    public const string SpaceIdClaim = "squid:upload_ticket_space_id";

    /// <summary>The app the ticket is for, 0 for one of the space's packages: which command the upload endpoint sends (which checks it against the ticket again).</summary>
    public const string ProjectIdClaim = "squid:upload_ticket_project_id";

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (Request.RouteValues[RouteValue] is not string ticket) return AuthenticateResult.NoResult();

        try
        {
            var caller = await tickets.AuthenticateAsync(ticket, Context.RequestAborted).ConfigureAwait(false);

            return AuthenticateResult.Success(new AuthenticationTicket(BuildPrincipal(caller), Scheme.Name));
        }
        catch (PackageUploadTicketInvalidException ex)
        {
            return AuthenticateResult.Fail(ex);
        }
    }

    protected override async Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        var error = SquidErrorResponses.From(new PackageUploadTicketInvalidException());

        Response.StatusCode = StatusCodes.Status401Unauthorized;
        Response.Headers.Append(HeaderNames.WWWAuthenticate, $"{Scheme.Name} error=\"invalid_token\"");

        await Response.WriteAsJsonAsync(error, PackageUploadEndpointJson.Options).ConfigureAwait(false);
    }

    public static int SpaceIdOf(ClaimsPrincipal principal) => IdOf(principal, SpaceIdClaim);

    public static int ProjectIdOf(ClaimsPrincipal principal) => IdOf(principal, ProjectIdClaim);

    private static int IdOf(ClaimsPrincipal principal, string claim) => int.TryParse(principal.FindFirst(claim)?.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : 0;

    private static ClaimsPrincipal BuildPrincipal(PackageUploadTicketCaller caller) => new(new ClaimsIdentity(
    [
        new Claim(ClaimTypes.NameIdentifier, caller.Ticket.UserId.ToString(CultureInfo.InvariantCulture)),
        new Claim(ClaimTypes.Name, caller.UserName ?? string.Empty),
        new Claim(SpaceIdClaim, caller.Ticket.SpaceId.ToString(CultureInfo.InvariantCulture)),
        new Claim(ProjectIdClaim, caller.Ticket.ProjectId.ToString(CultureInfo.InvariantCulture))
    ], AuthenticationSchemeConstants.PackageUploadTicketScheme));
}
