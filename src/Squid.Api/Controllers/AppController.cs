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

    /// <summary>The files Squid keeps for the app, by server, the newest first.</summary>
    [CanonicalRoute("GET", "{projectId:int}/kept-files")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetAppKeptFilesResponse))]
    public async Task<IActionResult> GetAppKeptFilesAsync([FromRoute] int projectId, CancellationToken ct)
    {
        var response = await mediator.RequestAsync<GetAppKeptFilesRequest, GetAppKeptFilesResponse>(new GetAppKeptFilesRequest { ProjectId = projectId }, ct).ConfigureAwait(false);

        return Ok(response);
    }

    /// <summary>Accepts that kept files are lost, after a publish failed with <c>kept_files_gone</c>: the next one starts with an empty folder. Changes nothing on the server.</summary>
    [CanonicalRoute("POST", "{projectId:int}/kept-files/{keptFilesId:int}/forget")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(ForgetAppKeptFilesResponse))]
    public async Task<IActionResult> ForgetAppKeptFilesAsync([FromRoute] int projectId, [FromRoute] int keptFilesId, CancellationToken ct)
    {
        var response = await mediator.SendAsync<ForgetAppKeptFilesCommand, ForgetAppKeptFilesResponse>(new ForgetAppKeptFilesCommand { ProjectId = projectId, KeptFilesId = keptFilesId }, ct).ConfigureAwait(false);

        return Ok(response);
    }

    /// <summary>What the server itself says about kept files: whether they are there, how large they are and which container has them.</summary>
    [CanonicalRoute("GET", "{projectId:int}/kept-files/{keptFilesId:int}/state")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetAppKeptFilesStateResponse))]
    public async Task<IActionResult> GetAppKeptFilesStateAsync([FromRoute] int projectId, [FromRoute] int keptFilesId, CancellationToken ct)
    {
        var response = await mediator.RequestAsync<GetAppKeptFilesStateRequest, GetAppKeptFilesStateResponse>(new GetAppKeptFilesStateRequest { ProjectId = projectId, KeptFilesId = keptFilesId }, ct).ConfigureAwait(false);

        return Ok(response);
    }

    /// <summary>Deletes kept files from the server for good. The body has the name of the app, typed by the person.</summary>
    [CanonicalRoute("DELETE", "{projectId:int}/kept-files/{keptFilesId:int}")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(DeleteAppKeptFilesResponse))]
    public async Task<IActionResult> DeleteAppKeptFilesAsync([FromBody] DeleteAppKeptFilesCommand command, CancellationToken ct)
    {
        var response = await mediator.SendAsync<DeleteAppKeptFilesCommand, DeleteAppKeptFilesResponse>(command, ct).ConfigureAwait(false);

        return Ok(response);
    }

    /// <summary>The databases Squid made for the app, one for each environment that has one, with their backups and restores.</summary>
    [CanonicalRoute("GET", "{projectId:int}/databases")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetAppDatabasesResponse))]
    public async Task<IActionResult> GetAppDatabasesAsync([FromRoute] int projectId, CancellationToken ct)
    {
        var response = await mediator.RequestAsync<GetAppDatabasesRequest, GetAppDatabasesResponse>(new GetAppDatabasesRequest { ProjectId = projectId }, ct).ConfigureAwait(false);

        return Ok(response);
    }

    /// <summary>Backs up a database of the app now. It answers at once.</summary>
    [CanonicalRoute("POST", "{projectId:int}/databases/{databaseId:int}/backups")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(BackUpAppDatabaseResponse))]
    public async Task<IActionResult> BackUpAppDatabaseAsync([FromRoute] int projectId, [FromRoute] int databaseId, CancellationToken ct)
    {
        var response = await mediator.SendAsync<BackUpAppDatabaseCommand, BackUpAppDatabaseResponse>(new BackUpAppDatabaseCommand { ProjectId = projectId, DatabaseId = databaseId }, ct).ConfigureAwait(false);

        return Ok(response);
    }

    /// <summary>Puts a backup in place of what a database of the app holds now, which is backed up first. It answers at once.</summary>
    [CanonicalRoute("POST", "{projectId:int}/databases/{databaseId:int}/backups/{backupId:int}/restore")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(RestoreAppDatabaseResponse))]
    public async Task<IActionResult> RestoreAppDatabaseAsync([FromRoute] int projectId, [FromRoute] int databaseId, [FromRoute] int backupId, CancellationToken ct)
    {
        var response = await mediator.SendAsync<RestoreAppDatabaseCommand, RestoreAppDatabaseResponse>(new RestoreAppDatabaseCommand { ProjectId = projectId, DatabaseId = databaseId, BackupId = backupId }, ct).ConfigureAwait(false);

        return Ok(response);
    }

    /// <summary>Accepts that the data of a database is lost or not needed, after a publish failed with <c>database_files_gone</c> or <c>database_elsewhere</c>: the next one starts with an empty one. Changes nothing on the server.</summary>
    [CanonicalRoute("POST", "{projectId:int}/databases/{databaseId:int}/forget")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(ForgetAppDatabaseResponse))]
    public async Task<IActionResult> ForgetAppDatabaseAsync([FromRoute] int projectId, [FromRoute] int databaseId, CancellationToken ct)
    {
        var response = await mediator.SendAsync<ForgetAppDatabaseCommand, ForgetAppDatabaseResponse>(new ForgetAppDatabaseCommand { ProjectId = projectId, DatabaseId = databaseId }, ct).ConfigureAwait(false);

        return Ok(response);
    }

    /// <summary>Deletes a database and its backups from the server for good. The body has the name of the app, typed by the person. It answers at once.</summary>
    [CanonicalRoute("DELETE", "{projectId:int}/databases/{databaseId:int}")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(DeleteAppDatabaseResponse))]
    public async Task<IActionResult> DeleteAppDatabaseAsync([FromBody] DeleteAppDatabaseCommand command, CancellationToken ct)
    {
        var response = await mediator.SendAsync<DeleteAppDatabaseCommand, DeleteAppDatabaseResponse>(command, ct).ConfigureAwait(false);

        return Ok(response);
    }

    /// <summary>The databases that apps which were deleted left on the servers, the newest first.</summary>
    [CanonicalRoute("GET", "deleted/databases")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetDatabasesOfDeletedAppsResponse))]
    public async Task<IActionResult> GetDatabasesOfDeletedAppsAsync([FromQuery] GetDatabasesOfDeletedAppsRequest request, CancellationToken ct)
    {
        var response = await mediator.RequestAsync<GetDatabasesOfDeletedAppsRequest, GetDatabasesOfDeletedAppsResponse>(request, ct).ConfigureAwait(false);

        return Ok(response);
    }

    /// <summary>The files that apps which were deleted left on the servers, the newest first.</summary>
    [CanonicalRoute("GET", "deleted/kept-files")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetKeptFilesOfDeletedAppsResponse))]
    public async Task<IActionResult> GetKeptFilesOfDeletedAppsAsync([FromQuery] GetKeptFilesOfDeletedAppsRequest request, CancellationToken ct)
    {
        var response = await mediator.RequestAsync<GetKeptFilesOfDeletedAppsRequest, GetKeptFilesOfDeletedAppsResponse>(request, ct).ConfigureAwait(false);

        return Ok(response);
    }
}
