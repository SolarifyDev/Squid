using Microsoft.AspNetCore.Authorization;
using Squid.Api.Routing;
using Squid.Message.Commands.Apps;
using Squid.Message.Requests.Apps;

namespace Squid.Api.Controllers;

/// <summary>Published apps for people who do not know environments, targets or roles, <c>api/v2/apps</c> (canonical only). Every app is an ordinary project underneath.</summary>
[ApiController]
[Authorize]
[Route("api/apps")]
[CanonicalRoutes("2026-12-22")]
public class AppController(IMediator mediator) : ControllerBase
{
    /// <summary>The published apps the caller may see, each with whether it is up, where it answers and what is wrong with it.</summary>
    [CanonicalRoute("GET", "")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetAppsResponse))]
    public async Task<IActionResult> GetAppsAsync([FromQuery] GetAppsRequest request, CancellationToken ct)
    {
        var response = await mediator.RequestAsync<GetAppsRequest, GetAppsResponse>(request, ct).ConfigureAwait(false);

        return Ok(response);
    }

    /// <summary>One app with its versions and settings.</summary>
    [CanonicalRoute("GET", "{projectId:int}")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetAppResponse))]
    public async Task<IActionResult> GetAppAsync([FromRoute] int projectId, CancellationToken ct)
    {
        var response = await mediator.RequestAsync<GetAppRequest, GetAppResponse>(new GetAppRequest { ProjectId = projectId }, ct).ConfigureAwait(false);

        return Ok(response);
    }

    /// <summary>Whether the app's steps are still as Squid made them. When a person changed them, publishing asks whether they stay (<c>steps: keep</c>) or are made again (<c>steps: replace</c>).</summary>
    [CanonicalRoute("GET", "{projectId:int}/steps")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetAppStepsResponse))]
    public async Task<IActionResult> GetAppStepsAsync([FromRoute] int projectId, CancellationToken ct)
    {
        var response = await mediator.RequestAsync<GetAppStepsRequest, GetAppStepsResponse>(new GetAppStepsRequest { ProjectId = projectId }, ct).ConfigureAwait(false);

        return Ok(response);
    }

    /// <summary>The variables the app runs with where it is published to, and whether the online version has each of them yet. The value of a secret is never in it. They are changed with a publish.</summary>
    [CanonicalRoute("GET", "{projectId:int}/variables")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetAppVariablesResponse))]
    public async Task<IActionResult> GetAppVariablesAsync([FromRoute] int projectId, CancellationToken ct)
    {
        var response = await mediator.RequestAsync<GetAppVariablesRequest, GetAppVariablesResponse>(new GetAppVariablesRequest { ProjectId = projectId }, ct).ConfigureAwait(false);

        return Ok(response);
    }

    /// <summary>The servers an app can run on; the ones that cannot be chosen now say why.</summary>
    [CanonicalRoute("GET", "servers")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetAppServersResponse))]
    public async Task<IActionResult> GetAppServersAsync([FromQuery] GetAppServersRequest request, CancellationToken ct)
    {
        var response = await mediator.RequestAsync<GetAppServersRequest, GetAppServersResponse>(request, ct).ConfigureAwait(false);

        return Ok(response);
    }

    /// <summary>Publishes a package version as a new app on one server, or as a new version of an app on the server it runs on. It returns once the deployment is queued.</summary>
    [CanonicalRoute("POST", "publish")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(PublishAppResponse))]
    public async Task<IActionResult> PublishAppAsync([FromBody] PublishAppCommand command, CancellationToken ct)
    {
        var response = await mediator.SendAsync<PublishAppCommand, PublishAppResponse>(command, ct).ConfigureAwait(false);

        return Ok(response);
    }

    /// <summary>
    /// Uploads a new version of the app's own package, for whoever may change the app. The request body is the file itself (not multipart); the other fields travel in the query string, for example
    /// <c>?fileName=shop.zip&amp;version=1.2.0</c>. Refused with 409 when the package is used elsewhere too, or the version exists. The body limit is lifted here because the push service enforces the
    /// package size limit itself, as it reads.
    /// </summary>
    [CanonicalRoute("POST", "{projectId:int}/versions")]
    [DisableRequestSizeLimit]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(PushAppVersionResponse))]
    public async Task<IActionResult> PushAppVersionAsync([FromQuery] PushAppVersionCommand command, CancellationToken ct)
    {
        command.Content = Request.Body;
        command.DeclaredSizeBytes = Request.ContentLength;

        var response = await mediator.SendAsync<PushAppVersionCommand, PushAppVersionResponse>(command, ct).ConfigureAwait(false);

        return Ok(response);
    }

    /// <summary>
    /// Issues a one-time upload URL for a new version of the app's own package. The file is then sent to that URL as the raw body, without an API key, within ten minutes, once; the answer carries a ready
    /// curl command. In page mode the size and SHA-256 may be left out. Refused with 409 when the package is used elsewhere too.
    /// </summary>
    [CanonicalRoute("POST", "{projectId:int}/upload-tickets")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(CreateAppUploadTicketResponse))]
    public async Task<IActionResult> CreateAppUploadTicketAsync([FromBody] CreateAppUploadTicketCommand command, CancellationToken ct)
    {
        var response = await mediator.SendAsync<CreateAppUploadTicketCommand, CreateAppUploadTicketResponse>(command, ct).ConfigureAwait(false);

        return Ok(response);
    }

    /// <summary>Deletes a version the caller has just uploaded to the app and could not publish: within the hour, while it is the newest and no release uses it. Any other version is refused with 409.</summary>
    [CanonicalRoute("DELETE", "{projectId:int}/versions/{version}")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(DeleteAppVersionResponse))]
    public async Task<IActionResult> DeleteAppVersionAsync([FromBody] DeleteAppVersionCommand command, CancellationToken ct)
    {
        var response = await mediator.SendAsync<DeleteAppVersionCommand, DeleteAppVersionResponse>(command, ct).ConfigureAwait(false);

        return Ok(response);
    }

    /// <summary>
    /// Publishes a commit of the repository the app was last published from, with the access token kept for it when there is one. It returns once the deployment is queued. Refused with 409 when the repository is at another
    /// commit than <c>seenCommit</c>, takes too long to read, or a person has to answer something first; <c>errorKind</c> says which.
    /// </summary>
    [CanonicalRoute("POST", "{projectId:int}/source/publish")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(PublishAppSourceResponse))]
    public async Task<IActionResult> PublishAppSourceAsync([FromBody] PublishAppSourceCommand command, CancellationToken ct)
    {
        var response = await mediator.SendAsync<PublishAppSourceCommand, PublishAppSourceResponse>(command, ct).ConfigureAwait(false);

        return Ok(response);
    }

    /// <summary>Forgets the access token kept for the app's private repository. The version online stays; the next publish from there needs a token again.</summary>
    [CanonicalRoute("DELETE", "{projectId:int}/source/access-token")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(RemoveAppAccessTokenResponse))]
    public async Task<IActionResult> RemoveAppAccessTokenAsync([FromRoute] int projectId, CancellationToken ct)
    {
        var response = await mediator.SendAsync<RemoveAppAccessTokenCommand, RemoveAppAccessTokenResponse>(new RemoveAppAccessTokenCommand { ProjectId = projectId }, ct).ConfigureAwait(false);

        return Ok(response);
    }
}
