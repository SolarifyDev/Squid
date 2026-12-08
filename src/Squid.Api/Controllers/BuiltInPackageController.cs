using Microsoft.AspNetCore.Authorization;
using Squid.Api.Routing;
using Squid.Message.Commands.BuiltInPackages;
using Squid.Message.Commands.Publishing;
using Squid.Message.Requests.BuiltInPackages;
using Squid.Message.Requests.Publishing;

namespace Squid.Api.Controllers;

/// <summary>
/// A space's built-in package feed. Pushing needs <c>FeedEdit</c> and reading needs <c>FeedView</c>, enforced by the <c>[RequiresPermission]</c> attribute on each
/// command and request in the Mediator pipeline. Canonical routes address a package and a version in the path (<c>packages/Acme.Web/versions/1.2.3-beta.1+build.5</c>).
/// </summary>
[ApiController]
[Authorize]
[Route("api/builtin-feed")]
[CanonicalRoutes("2026-12-02", Resource = "packages")]
public class BuiltInPackageController(IMediator mediator) : ControllerBase
{
    /// <summary>
    /// Pushes a package. The request body is the file itself (not multipart), read as a stream into a temp file, so a large package never sits in memory;
    /// the other fields travel in the query string, for example <c>?spaceId=1&amp;fileName=Acme.Web.1.2.3.zip</c>. The body limit is lifted here because the push service
    /// enforces the package size limit itself, as it reads.
    /// </summary>
    [HttpPost("packages/push")]
    [CanonicalRoute("POST", "{packageId}/versions")]
    [DisableRequestSizeLimit]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(PushBuiltInPackageResponse))]
    public async Task<IActionResult> PushBuiltInPackageAsync([FromQuery] PushBuiltInPackageCommand command, CancellationToken ct)
    {
        command.Content = Request.Body;
        command.DeclaredSizeBytes = Request.ContentLength;

        var response = await mediator.SendAsync<PushBuiltInPackageCommand, PushBuiltInPackageResponse>(command, ct).ConfigureAwait(false);

        return Ok(response);
    }

    /// <summary>
    /// Issues a one-time upload URL for one file of the given size and SHA-256 (canonical only). The file is then sent to that URL as the raw body,
    /// without an API key, within ten minutes, once; the answer carries a ready curl command. In page mode the size and SHA-256 may be left out: a
    /// person chooses the file on the upload page, which declares both with the upload. Needs <c>FeedEdit</c>.
    /// </summary>
    [CanonicalRoute("POST", "{packageId}/upload-tickets")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(CreatePackageUploadTicketResponse))]
    public async Task<IActionResult> CreatePackageUploadTicketAsync([FromBody] CreatePackageUploadTicketCommand command, CancellationToken ct)
    {
        var response = await mediator.SendAsync<CreatePackageUploadTicketCommand, CreatePackageUploadTicketResponse>(command, ct).ConfigureAwait(false);

        return Ok(response);
    }

    [HttpGet("packages")]
    [SucceededBy(nameof(ListBuiltInPackagePageAsync))]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(ListBuiltInPackagesResponse))]
    public async Task<IActionResult> ListBuiltInPackagesAsync([FromQuery] ListBuiltInPackagesRequest request, CancellationToken ct)
    {
        var response = await mediator.RequestAsync<ListBuiltInPackagesRequest, ListBuiltInPackagesResponse>(request, ct).ConfigureAwait(false);

        return Ok(response);
    }

    [CanonicalRoute("GET", "")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(BuiltInPackageListResponse))]
    public async Task<IActionResult> ListBuiltInPackagePageAsync([FromQuery] BuiltInPackageListRequest request, CancellationToken ct)
    {
        var response = await mediator.RequestAsync<BuiltInPackageListRequest, BuiltInPackageListResponse>(request, ct).ConfigureAwait(false);

        return Ok(response);
    }

    [HttpGet("packages/versions")]
    [SucceededBy(nameof(ListBuiltInPackageVersionPageAsync))]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(ListBuiltInPackageVersionsResponse))]
    public async Task<IActionResult> ListBuiltInPackageVersionsAsync([FromQuery] ListBuiltInPackageVersionsRequest request, CancellationToken ct)
    {
        var response = await mediator.RequestAsync<ListBuiltInPackageVersionsRequest, ListBuiltInPackageVersionsResponse>(request, ct).ConfigureAwait(false);

        return Ok(response);
    }

    [CanonicalRoute("GET", "{packageId}/versions")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(BuiltInPackageVersionListResponse))]
    public async Task<IActionResult> ListBuiltInPackageVersionPageAsync([FromQuery] BuiltInPackageVersionListRequest request, CancellationToken ct)
    {
        var response = await mediator.RequestAsync<BuiltInPackageVersionListRequest, BuiltInPackageVersionListResponse>(request, ct).ConfigureAwait(false);

        return Ok(response);
    }

    [HttpGet("packages/version")]
    [CanonicalRoute("GET", "{packageId}/versions/{version}")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetBuiltInPackageVersionResponse))]
    public async Task<IActionResult> GetBuiltInPackageVersionAsync([FromQuery] GetBuiltInPackageVersionRequest request, CancellationToken ct)
    {
        var response = await mediator.RequestAsync<GetBuiltInPackageVersionRequest, GetBuiltInPackageVersionResponse>(request, ct).ConfigureAwait(false);

        return Ok(response);
    }

    /// <summary>The recipes that fit a stored version, best first with their reasons, and the facts inspection found in it.</summary>
    [HttpGet("packages/version/recipes")]
    [CanonicalRoute("GET", "{packageId}/versions/{version}/recipe-recommendations")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetRecipeRecommendationsResponse))]
    public async Task<IActionResult> GetRecipeRecommendationsAsync([FromQuery] GetRecipeRecommendationsRequest request, CancellationToken ct)
    {
        var response = await mediator.RequestAsync<GetRecipeRecommendationsRequest, GetRecipeRecommendationsResponse>(request, ct).ConfigureAwait(false);

        return Ok(response);
    }

    /// <summary>
    /// Publishes a stored version as an app: picks the recipe, creates (or reuses) the package's project and process, creates the release and starts the deployment.
    /// Needs <c>FeedView</c>, <c>ProjectCreate</c>, <c>ProcessEdit</c>, <c>ReleaseCreate</c> and <c>DeploymentCreate</c>.
    /// </summary>
    [HttpPost("packages/publish")]
    [CanonicalRoute("POST", "{packageId}/versions/{version}/publications")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(PublishPackageResponse))]
    public async Task<IActionResult> PublishPackageAsync([FromBody] PublishPackageCommand command, CancellationToken ct)
    {
        var response = await mediator.SendAsync<PublishPackageCommand, PublishPackageResponse>(command, ct).ConfigureAwait(false);

        return Ok(response);
    }

    /// <summary>Deletes one stored version. Refused with 409 while a release selects it. Needs <c>FeedEdit</c>.</summary>
    [HttpPost("packages/version/delete")]
    [CanonicalRoute("DELETE", "{packageId}/versions/{version}")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(DeleteBuiltInPackageVersionResponse))]
    public async Task<IActionResult> DeleteBuiltInPackageVersionAsync([FromBody] DeleteBuiltInPackageVersionCommand command, CancellationToken ct)
    {
        var response = await mediator.SendAsync<DeleteBuiltInPackageVersionCommand, DeleteBuiltInPackageVersionResponse>(command, ct).ConfigureAwait(false);

        return Ok(response);
    }

    /// <summary>How long the space's built-in feed keeps package versions; keep forever until it is set.</summary>
    [HttpGet("retention")]
    [CanonicalRoute("GET", "retention-policy")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetBuiltInRepositoryRetentionResponse))]
    public async Task<IActionResult> GetBuiltInRepositoryRetentionAsync([FromQuery] GetBuiltInRepositoryRetentionRequest request, CancellationToken ct)
    {
        var response = await mediator.RequestAsync<GetBuiltInRepositoryRetentionRequest, GetBuiltInRepositoryRetentionResponse>(request, ct).ConfigureAwait(false);

        return Ok(response);
    }

    [HttpPost("retention")]
    [CanonicalRoute("POST", "retention-policy")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(SetBuiltInRepositoryRetentionResponse))]
    public async Task<IActionResult> SetBuiltInRepositoryRetentionAsync([FromBody] SetBuiltInRepositoryRetentionCommand command, CancellationToken ct)
    {
        var response = await mediator.SendAsync<SetBuiltInRepositoryRetentionCommand, SetBuiltInRepositoryRetentionResponse>(command, ct).ConfigureAwait(false);

        return Ok(response);
    }

    /// <summary>What a retention run keeping <c>days</c> days would delete right now.</summary>
    [HttpGet("retention/preview")]
    [CanonicalRoute("GET", "retention-policy/preview")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(PreviewBuiltInRepositoryRetentionResponse))]
    public async Task<IActionResult> PreviewBuiltInRepositoryRetentionAsync([FromQuery] PreviewBuiltInRepositoryRetentionRequest request, CancellationToken ct)
    {
        var response = await mediator.RequestAsync<PreviewBuiltInRepositoryRetentionRequest, PreviewBuiltInRepositoryRetentionResponse>(request, ct).ConfigureAwait(false);

        return Ok(response);
    }

    /// <summary>What the space's built-in repository holds and which package store it keeps it in.</summary>
    [HttpGet("summary")]
    [CanonicalRoute("GET", "summary")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetBuiltInRepositorySummaryResponse))]
    public async Task<IActionResult> GetBuiltInRepositorySummaryAsync([FromQuery] GetBuiltInRepositorySummaryRequest request, CancellationToken ct)
    {
        var response = await mediator.RequestAsync<GetBuiltInRepositorySummaryRequest, GetBuiltInRepositorySummaryResponse>(request, ct).ConfigureAwait(false);

        return Ok(response);
    }
}
