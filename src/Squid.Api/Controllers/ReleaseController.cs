using Squid.Api.Routing;
using Squid.Message.Commands.Deployments.Release;
using Squid.Message.Requests.Deployments.Release;

namespace Squid.Api.Controllers;

[ApiController]
[Route("api/releases")]
[CanonicalRoutes("2026-12-01")]
public class ReleaseController : ControllerBase
{
    private readonly IMediator _mediator;

    public ReleaseController(IMediator mediator)
    {
        _mediator = mediator;
    }
    
    [HttpPost("create")]
    [CanonicalRoute("POST", "", CreatedAt = nameof(GetReleaseAsync))]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(CreateReleaseResponse))]
    public async Task<IActionResult> CreateReleaseAsync([FromBody] CreateReleaseCommand command)
    {
        var response = await _mediator.SendAsync<CreateReleaseCommand, CreateReleaseResponse>(command).ConfigureAwait(false);

        return Ok(response);
    }
    
    [HttpPost("update")]
    [CanonicalRoute("PUT", "{id:int}")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(UpdateReleaseResponse))]
    public async Task<IActionResult> UpdateReleaseAsync([FromBody] UpdateReleaseCommand command)
    {
        var response = await _mediator.SendAsync<UpdateReleaseCommand, UpdateReleaseResponse>(command).ConfigureAwait(false);

        return Ok(response);
    }
    
    [HttpPost("update-variables")]
    [SucceededBy(nameof(UpdateReleaseVariableSnapshotAsync))]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<IActionResult> UpdateReleaseVariableAsync([FromBody] UpdateReleaseVariableCommand command)
    {
        await _mediator.SendAsync(command).ConfigureAwait(false);

        return Ok();
    }

    [CanonicalRoute("PUT", "{id:int}/variable-snapshot")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(UpdateReleaseVariableResponse))]
    public async Task<IActionResult> UpdateReleaseVariableSnapshotAsync([FromQuery] UpdateReleaseVariableCommand command)
    {
        var response = await _mediator.SendAsync<UpdateReleaseVariableCommand, UpdateReleaseVariableResponse>(command).ConfigureAwait(false);

        return Ok(response);
    }
    
    [HttpPost("delete")]
    [SucceededBy(nameof(DeleteReleaseByIdAsync))]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(DeleteReleaseResponse))]
    public async Task<IActionResult> DeleteReleaseAsync([FromBody] DeleteReleaseCommand command)
    {
        var response = await _mediator.SendAsync<DeleteReleaseCommand, DeleteReleaseResponse>(command).ConfigureAwait(false);

        return Ok(response);
    }

    [CanonicalRoute("DELETE", "{id:int}")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(DeleteReleaseByIdResponse))]
    public async Task<IActionResult> DeleteReleaseByIdAsync([FromQuery] DeleteReleaseByIdCommand command)
    {
        var response = await _mediator.SendAsync<DeleteReleaseByIdCommand, DeleteReleaseByIdResponse>(command).ConfigureAwait(false);

        return Ok(response);
    }
    
    [HttpGet("list")]
    [SucceededBy(nameof(ListReleasesAsync))]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetReleasesResponse))]
    public async Task<IActionResult> GetReleasesAsync([FromQuery] GetReleasesRequest request)
    {
        var response = await _mediator.RequestAsync<GetReleasesRequest, GetReleasesResponse>(request).ConfigureAwait(false);

        return Ok(response);
    }

    [CanonicalRoute("GET", "")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(ListReleasesResponse))]
    public async Task<IActionResult> ListReleasesAsync([FromQuery] ListReleasesRequest request)
    {
        var response = await _mediator.RequestAsync<ListReleasesRequest, ListReleasesResponse>(request).ConfigureAwait(false);

        return Ok(response);
    }

    [HttpGet("{releaseId:int}")]
    [SucceededBy(nameof(GetReleaseAsync))]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetReleaseDetailResponse))]
    public async Task<IActionResult> GetReleaseDetailAsync(int releaseId, [FromQuery] bool includeDeploymentSummary = false)
    {
        var request = new GetReleaseDetailRequest { ReleaseId = releaseId, IncludeDeploymentSummary = includeDeploymentSummary };
        var response = await _mediator.RequestAsync<GetReleaseDetailRequest, GetReleaseDetailResponse>(request).ConfigureAwait(false);

        return Ok(response);
    }

    [CanonicalRoute("GET", "{id:int}")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetReleaseDetailResponse))]
    public async Task<IActionResult> GetReleaseAsync([FromQuery] GetReleaseDetailRequest request)
    {
        var response = await _mediator.RequestAsync<GetReleaseDetailRequest, GetReleaseDetailResponse>(request).ConfigureAwait(false);

        return Ok(response);
    }

    [HttpGet("{releaseId:int}/variable-snapshot")]
    [SucceededBy(nameof(GetVariableSnapshotAsync))]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetReleaseVariableSnapshotResponse))]
    public async Task<IActionResult> GetReleaseVariableSnapshotAsync(int releaseId)
    {
        var request = new GetReleaseVariableSnapshotRequest { ReleaseId = releaseId };
        var response = await _mediator.RequestAsync<GetReleaseVariableSnapshotRequest, GetReleaseVariableSnapshotResponse>(request).ConfigureAwait(false);

        return Ok(response);
    }

    [CanonicalRoute("GET", "{id:int}/variable-snapshot")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetReleaseVariableSnapshotResponse))]
    public async Task<IActionResult> GetVariableSnapshotAsync([FromQuery] GetReleaseVariableSnapshotRequest request)
    {
        var response = await _mediator.RequestAsync<GetReleaseVariableSnapshotRequest, GetReleaseVariableSnapshotResponse>(request).ConfigureAwait(false);

        return Ok(response);
    }

    [HttpGet("{releaseId:int}/progression")]
    [SucceededBy(nameof(GetProgressionAsync))]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetReleaseProgressionResponse))]
    public async Task<IActionResult> GetReleaseProgressionAsync(int releaseId)
    {
        var request = new GetReleaseProgressionRequest { ReleaseId = releaseId };
        var response = await _mediator.RequestAsync<GetReleaseProgressionRequest, GetReleaseProgressionResponse>(request).ConfigureAwait(false);

        return Ok(response);
    }

    [CanonicalRoute("GET", "{id:int}/progression")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetReleaseProgressionResponse))]
    public async Task<IActionResult> GetProgressionAsync([FromQuery] GetReleaseProgressionRequest request)
    {
        var response = await _mediator.RequestAsync<GetReleaseProgressionRequest, GetReleaseProgressionResponse>(request).ConfigureAwait(false);

        return Ok(response);
    }
}