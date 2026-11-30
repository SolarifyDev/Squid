using Squid.Api.Routing;
using Squid.Message.Commands.TargetTag;
using Squid.Message.Requests.TargetTag;

namespace Squid.Api.Controllers;

[ApiController]
[Route("api/target-tags")]
[CanonicalRoutes("2026-11-29")]
public class TargetTagController : ControllerBase
{
    private readonly IMediator _mediator;

    public TargetTagController(IMediator mediator)
    {
        _mediator = mediator;
    }

    [HttpPost("create")]
    [CanonicalRoute("POST", "")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(CreateTargetTagResponse))]
    public async Task<IActionResult> CreateTargetTagAsync([FromBody] CreateTargetTagCommand command)
    {
        var response = await _mediator.SendAsync<CreateTargetTagCommand, CreateTargetTagResponse>(command).ConfigureAwait(false);

        return Ok(response);
    }

    [HttpPost("delete")]
    [SucceededBy(nameof(DeleteTargetTagAsync))]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(DeleteTargetTagsResponse))]
    public async Task<IActionResult> DeleteTargetTagsAsync([FromBody] DeleteTargetTagsCommand command)
    {
        var response = await _mediator.SendAsync<DeleteTargetTagsCommand, DeleteTargetTagsResponse>(command).ConfigureAwait(false);

        return Ok(response);
    }

    [HttpGet("list")]
    [SucceededBy(nameof(ListTargetTagsAsync))]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetTargetTagsResponse))]
    public async Task<IActionResult> GetTargetTagsAsync([FromQuery] GetTargetTagsRequest request)
    {
        var response = await _mediator.RequestAsync<GetTargetTagsRequest, GetTargetTagsResponse>(request).ConfigureAwait(false);

        return Ok(response);
    }

    [CanonicalRoute("GET", "")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(ListTargetTagsResponse))]
    public async Task<IActionResult> ListTargetTagsAsync([FromQuery] ListTargetTagsRequest request)
    {
        var response = await _mediator.RequestAsync<ListTargetTagsRequest, ListTargetTagsResponse>(request).ConfigureAwait(false);

        return Ok(response);
    }

    [CanonicalRoute("DELETE", "{id:int}")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(DeleteTargetTagResponse))]
    public async Task<IActionResult> DeleteTargetTagAsync([FromQuery] DeleteTargetTagCommand command)
    {
        var response = await _mediator.SendAsync<DeleteTargetTagCommand, DeleteTargetTagResponse>(command).ConfigureAwait(false);

        return Ok(response);
    }
}
