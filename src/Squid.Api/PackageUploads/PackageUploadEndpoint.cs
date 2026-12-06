using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Routing;
using Squid.Api.Authentication.UploadTicket;
using Squid.Api.Errors;
using Squid.Core.Services.Packages.BuiltIn.Uploads;
using Squid.Message.Commands.BuiltInPackages;
using Squid.Message.Constants;
using Squid.Message.Response;

namespace Squid.Api.PackageUploads;

/// <summary>
/// The one-time package upload endpoint: <c>POST /api/v2/package-uploads/{ticket}</c>, the file as the raw body (not multipart), no API key. It
/// accepts only the ticket scheme, so no other credential reaches it and the ticket reaches nothing else. It sends one
/// <see cref="UploadPackageWithTicketCommand"/> through the Mediator pipe (authorization of the ticket's caller, space, validation) and answers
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
        var command = new UploadPackageWithTicketCommand { Ticket = ticket, SpaceId = PackageUploadTicketAuthenticationHandler.SpaceIdOf(context.User), DeclaredSizeBytes = context.Request.ContentLength, Content = context.Request.Body };

        try
        {
            var response = await mediator.SendAsync<UploadPackageWithTicketCommand, UploadPackageWithTicketResponse>(command, context.RequestAborted).ConfigureAwait(false);

            await WriteAsync(context, StatusCodes.Status200OK, response).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await WriteErrorAsync(context, ex).ConfigureAwait(false);
        }
    }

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
