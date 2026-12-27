using System.Text.Json;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Routing;
using Squid.Api.Authentication.UploadTicket;
using Squid.Api.Errors;
using Squid.Core.Services.Packages.BuiltIn.Uploads;
using Squid.Message.Commands.Apps;
using Squid.Message.Commands.BuiltInPackages;
using Squid.Message.Constants;
using Squid.Message.Response;

namespace Squid.Api.PackageUploads;

/// <summary>
/// The one-time package upload endpoint: <c>POST /api/v2/package-uploads/{ticket}</c>, the file as the raw body (not multipart), no API key. It
/// accepts only the ticket scheme, so no other credential reaches it and the ticket reaches nothing else. It sends one
/// <see cref="UploadPackageWithTicketCommand"/> (or, for a ticket of an app, <see cref="UploadAppVersionWithTicketCommand"/>) through the Mediator pipe (authorization of the ticket's caller, space, validation), with the
/// file's size and SHA-256 the upload page declares (<see cref="PackageUploadHeaders"/>) and the user of the signed-in session it also carries
/// (a JWT, read only to bind a ticket that names no file to its owner), and answers
/// with real HTTP statuses (200 with the push result; 4xx/5xx with the error envelope), so <c>curl -f</c> fails on a refused upload. The body
/// limit is lifted here because the push enforces the package limit itself, as it reads. Not part of the API description or the agent catalog.
/// </summary>
public static class PackageUploadEndpoint
{
    public static IEndpointConventionBuilder MapSquidPackageUploads(this IEndpointRouteBuilder endpoints)
    {
        var ticketOnly = new AuthorizationPolicyBuilder(AuthenticationSchemeConstants.PackageUploadTicketScheme).RequireAuthenticatedUser().Build();

        return endpoints.MapPost($"{PackageUploadUrls.Path}/{{{PackageUploadTicketAuthenticationHandler.RouteValue}}}", UploadAsync).RequireAuthorization(ticketOnly).WithMetadata(new DisableRequestSizeLimitAttribute()).ExcludeFromDescription();
    }

    private static async Task UploadAsync(HttpContext context, string ticket, IMediator mediator)
    {
        var projectId = PackageUploadTicketAuthenticationHandler.ProjectIdOf(context.User);

        try
        {
            SquidResponse response = projectId == 0
                ? await mediator.SendAsync<UploadPackageWithTicketCommand, UploadPackageWithTicketResponse>(await ReadAsync(context, ticket, new UploadPackageWithTicketCommand()).ConfigureAwait(false), context.RequestAborted).ConfigureAwait(false)
                : await mediator.SendAsync<UploadAppVersionWithTicketCommand, UploadAppVersionWithTicketResponse>(await ReadAsync(context, ticket, new UploadAppVersionWithTicketCommand { ProjectId = projectId }).ConfigureAwait(false), context.RequestAborted).ConfigureAwait(false);

            await WriteAsync(context, StatusCodes.Status200OK, response).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await WriteErrorAsync(context, ex).ConfigureAwait(false);
        }
    }

    private static async Task<T> ReadAsync<T>(HttpContext context, string ticket, T upload) where T : TicketedPackageUpload
    {
        upload.Ticket = ticket;
        upload.SpaceId = PackageUploadTicketAuthenticationHandler.SpaceIdOf(context.User);
        upload.SessionUserId = await SessionUserIdAsync(context).ConfigureAwait(false);
        upload.DeclaredSizeBytes = context.Request.ContentLength;
        upload.FileSizeBytes = DeclaredFileSize(context.Request);
        upload.FileSha256 = context.Request.Headers[PackageUploadHeaders.Sha256].FirstOrDefault();
        upload.Content = context.Request.Body;

        return upload;
    }

    // The signed-in session (JWT) the upload carries besides the ticket, if any: a page-mode ticket stores a file only for its owner's session. An
    // API key is no session (an agent holds those), so only the bearer scheme is read; it never authorizes the request, the ticket does.
    private static async Task<int?> SessionUserIdAsync(HttpContext context)
    {
        var session = await context.AuthenticateAsync(JwtBearerDefaults.AuthenticationScheme).ConfigureAwait(false);

        return session.Succeeded && int.TryParse(session.Principal?.FindFirst(ClaimTypes.NameIdentifier)?.Value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var id) ? id : null;
    }

    // What the upload page declares (a ticket that names no file needs it); a value that is not a number is no declaration.
    private static long? DeclaredFileSize(HttpRequest request) => long.TryParse(request.Headers[PackageUploadHeaders.SizeBytes].FirstOrDefault(), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var size) ? size : null;

    private static async Task WriteErrorAsync(HttpContext context, Exception exception)
    {
        var error = SquidErrorResponses.From(exception);

        if ((int)error.Code >= 500) Log.Error(exception, "Package upload with a ticket failed");
        else Log.Warning("Package upload with a ticket refused: {Message}", exception.Message);

        await WriteAsync(context, (int)error.Code, error).ConfigureAwait(false);
    }

    private static Task WriteAsync(HttpContext context, int status, SquidResponse response)
    {
        context.Response.StatusCode = status;

        return context.Response.WriteAsJsonAsync(response, response.GetType(), PackageUploadEndpointJson.Options);
    }
}

/// <summary>How the upload endpoint and its challenge write the envelope: the web defaults REST answers with.</summary>
public static class PackageUploadEndpointJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);
}
