using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Squid.Api.Routing;
using Squid.Message.Commands.OctopusImport;
using Squid.Message.Requests.OctopusImport;

namespace Squid.Api.Controllers;

[Authorize]
[ApiController]
[Route("api/octopus-import")]
[CanonicalRoutes("2026-12-02", Resource = "octopus-imports")]
public class OctopusImportController : ControllerBase
{
    private readonly IMediator _mediator;

    public OctopusImportController(IMediator mediator)
    {
        _mediator = mediator;
    }

    [HttpPost("upload")]
    [CanonicalRoute("POST", "uploads", CreatedAt = nameof(GetOctopusImportAsync))]
    [Consumes("multipart/form-data")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(UploadOctopusImportResponse))]
    public async Task<IActionResult> UploadAsync(
        [FromForm] UploadOctopusImportForm request,
        CancellationToken cancellationToken)
    {
        if (request?.File == null)
        {
            return Ok(new UploadOctopusImportResponse
            {
                Code = System.Net.HttpStatusCode.BadRequest,
                Msg = "Octopus import upload requires a file."
            });
        }

        await using var stream = request.File.OpenReadStream();
        var response = await _mediator
            .SendAsync<UploadOctopusImportCommand, UploadOctopusImportResponse>(
                new UploadOctopusImportCommand
                {
                    SpaceId = request.SpaceId,
                    Password = request.Password,
                    FileName = request.File.FileName,
                    ContentType = request.File.ContentType,
                    SizeBytes = request.File.Length,
                    Content = stream
                },
                cancellationToken)
            .ConfigureAwait(false);

        return Ok(response);
    }

    public class UploadOctopusImportForm
    {
        public IFormFile File { get; set; }

        public string Password { get; set; }

        public int? SpaceId { get; set; }
    }

    [HttpPost("{sessionId:guid}/extract")]
    [CanonicalRoute("POST", "{sessionId:guid}/extraction")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(ExtractOctopusImportResponse))]
    public async Task<IActionResult> ExtractAsync(
        Guid sessionId,
        [FromQuery] int? spaceId,
        CancellationToken cancellationToken)
    {
        var response = await _mediator
            .SendAsync<ExtractOctopusImportCommand, ExtractOctopusImportResponse>(
                new ExtractOctopusImportCommand
                {
                    SessionId = sessionId,
                    SpaceId = spaceId
                },
                cancellationToken)
            .ConfigureAwait(false);

        return Ok(response);
    }

    [HttpGet("{sessionId:guid}/preview")]
    [SucceededBy(nameof(GetOctopusImportPreviewAsync))]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetOctopusImportPreviewResponse))]
    public async Task<IActionResult> PreviewAsync(
        Guid sessionId,
        [FromQuery] int? spaceId,
        CancellationToken cancellationToken)
    {
        var response = await _mediator
            .RequestAsync<GetOctopusImportPreviewRequest, GetOctopusImportPreviewResponse>(
                new GetOctopusImportPreviewRequest
                {
                    SessionId = sessionId,
                    SpaceId = spaceId
                },
                cancellationToken)
            .ConfigureAwait(false);

        return Ok(response);
    }

    [HttpPost("{sessionId:guid}/validate")]
    [CanonicalRoute("POST", "{sessionId:guid}/validation")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(ValidateOctopusImportResponse))]
    public async Task<IActionResult> ValidateAsync(
        Guid sessionId,
        [FromQuery] int? spaceId,
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] ValidateOctopusImportCommand command,
        CancellationToken cancellationToken)
    {
        command ??= new ValidateOctopusImportCommand();
        command.SessionId = sessionId;
        command.SpaceId = spaceId ?? command.SpaceId;

        var response = await _mediator
            .SendAsync<ValidateOctopusImportCommand, ValidateOctopusImportResponse>(
                command,
                cancellationToken)
            .ConfigureAwait(false);

        return Ok(response);
    }

    [HttpPost("{sessionId:guid}/confirm")]
    [CanonicalRoute("POST", "{sessionId:guid}/confirmation")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(ConfirmOctopusImportResponse))]
    public async Task<IActionResult> ConfirmAsync([FromRoute] Guid sessionId, [FromQuery] ConfirmOctopusImportCommand command, CancellationToken cancellationToken)
    {
        command.SessionId = sessionId;

        var response = await _mediator.SendAsync<ConfirmOctopusImportCommand, ConfirmOctopusImportResponse>(command, cancellationToken).ConfigureAwait(false);

        return Ok(response);
    }

    [HttpPost("history/probe")]
    [CanonicalRoute("POST", "server-probes")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(ProbeOctopusServerResponse))]
    public async Task<IActionResult> ProbeServerAsync([FromBody] ProbeOctopusServerCommand command, CancellationToken cancellationToken)
    {
        var response = await _mediator.SendAsync<ProbeOctopusServerCommand, ProbeOctopusServerResponse>(command, cancellationToken).ConfigureAwait(false);

        return Ok(response);
    }

    [HttpPost("connect")]
    [CanonicalRoute("POST", "connections", CreatedAt = nameof(GetOctopusImportAsync))]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(ConnectOctopusImportResponse))]
    public async Task<IActionResult> ConnectAsync([FromBody] ConnectOctopusImportCommand command, CancellationToken cancellationToken)
    {
        var response = await _mediator.SendAsync<ConnectOctopusImportCommand, ConnectOctopusImportResponse>(command, cancellationToken).ConfigureAwait(false);

        return Ok(response);
    }

    [HttpPost("{sessionId:guid}/history/fetch")]
    [CanonicalRoute("POST", "{sessionId:guid}/history-fetch")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(FetchOctopusImportHistoryResponse))]
    public async Task<IActionResult> FetchHistoryAsync([FromRoute] Guid sessionId, [FromBody] FetchOctopusImportHistoryCommand command, CancellationToken cancellationToken)
    {
        command.SessionId = sessionId;

        var response = await _mediator.SendAsync<FetchOctopusImportHistoryCommand, FetchOctopusImportHistoryResponse>(command, cancellationToken).ConfigureAwait(false);

        return Ok(response);
    }

    // A POST, like the probe: the API key travels in the body, never in the query string.
    [HttpPost("history/projects")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(ListOctopusServerProjectsResponse))]
    public async Task<IActionResult> ListServerProjectsAsync([FromBody] ListOctopusServerProjectsRequest request, CancellationToken cancellationToken)
    {
        var response = await _mediator.RequestAsync<ListOctopusServerProjectsRequest, ListOctopusServerProjectsResponse>(request, cancellationToken).ConfigureAwait(false);

        return Ok(response);
    }

    [HttpGet("{sessionId:guid}/projects")]
    [CanonicalRoute("GET", "{sessionId:guid}/projects")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetOctopusImportProjectsResponse))]
    public async Task<IActionResult> ProjectsAsync([FromRoute] Guid sessionId, [FromQuery] GetOctopusImportProjectsRequest request, CancellationToken cancellationToken)
    {
        request.SessionId = sessionId;

        var response = await _mediator.RequestAsync<GetOctopusImportProjectsRequest, GetOctopusImportProjectsResponse>(request, cancellationToken).ConfigureAwait(false);

        return Ok(response);
    }

    [HttpPut("{sessionId:guid}/projects/selection")]
    [CanonicalRoute("POST", "{sessionId:guid}/project-selection")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(SelectOctopusImportProjectsResponse))]
    public async Task<IActionResult> SelectProjectsAsync([FromRoute] Guid sessionId, [FromBody] SelectOctopusImportProjectsCommand command, CancellationToken cancellationToken)
    {
        command.SessionId = sessionId;

        var response = await _mediator.SendAsync<SelectOctopusImportProjectsCommand, SelectOctopusImportProjectsResponse>(command, cancellationToken).ConfigureAwait(false);

        return Ok(response);
    }

    // The current user's import sessions in the space that a reloaded page can continue; never the API key or anything secret.
    [HttpGet("sessions")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(ListOctopusImportSessionsResponse))]
    public async Task<IActionResult> SessionsAsync([FromQuery] ListOctopusImportSessionsRequest request, CancellationToken cancellationToken)
    {
        var response = await _mediator.RequestAsync<ListOctopusImportSessionsRequest, ListOctopusImportSessionsResponse>(request, cancellationToken).ConfigureAwait(false);

        return Ok(response);
    }

    [HttpGet("{sessionId:guid}/status")]
    [SucceededBy(nameof(GetOctopusImportAsync))]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetOctopusImportStatusResponse))]
    public async Task<IActionResult> StatusAsync(
        Guid sessionId,
        [FromQuery] int? spaceId,
        CancellationToken cancellationToken)
    {
        var response = await _mediator
            .RequestAsync<GetOctopusImportStatusRequest, GetOctopusImportStatusResponse>(
                new GetOctopusImportStatusRequest
                {
                    SessionId = sessionId,
                    SpaceId = spaceId
                },
                cancellationToken)
            .ConfigureAwait(false);

        return Ok(response);
    }

    // The import session itself: its state and what blocks it.
    [CanonicalRoute("GET", "{sessionId:guid}")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetOctopusImportStatusResponse))]
    public async Task<IActionResult> GetOctopusImportAsync([FromQuery] GetOctopusImportStatusRequest request, CancellationToken cancellationToken)
    {
        var response = await _mediator.RequestAsync<GetOctopusImportStatusRequest, GetOctopusImportStatusResponse>(request, cancellationToken).ConfigureAwait(false);

        return Ok(response);
    }

    // A bounded long poll (at most 25 seconds): answers once the import ended; the request's abort ends the wait.
    [CanonicalRoute("GET", "{sessionId:guid}/wait")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(WaitOctopusImportResponse))]
    public async Task<IActionResult> WaitOctopusImportAsync([FromQuery] WaitOctopusImportRequest request, CancellationToken cancellationToken)
    {
        var response = await _mediator.RequestAsync<WaitOctopusImportRequest, WaitOctopusImportResponse>(request, cancellationToken).ConfigureAwait(false);

        return Ok(response);
    }

    [CanonicalRoute("GET", "{sessionId:guid}/preview")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetOctopusImportPreviewResponse))]
    public async Task<IActionResult> GetOctopusImportPreviewAsync([FromQuery] GetOctopusImportPreviewRequest request, CancellationToken cancellationToken)
    {
        var response = await _mediator.RequestAsync<GetOctopusImportPreviewRequest, GetOctopusImportPreviewResponse>(request, cancellationToken).ConfigureAwait(false);

        return Ok(response);
    }
}
