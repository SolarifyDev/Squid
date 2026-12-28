using Squid.Api.Routing;
using Squid.Message.Commands.Spaces;
using Squid.Message.Requests.Spaces;

namespace Squid.Api.Controllers;

[ApiController]
[Route("api/spaces")]
[CanonicalRoutes("2026-12-02")]
public class SpaceController : ControllerBase
{
    private readonly IMediator _mediator;

    public SpaceController(IMediator mediator)
    {
        _mediator = mediator;
    }

    [HttpGet("list")]
    [SucceededBy(nameof(ListSpacesAsync))]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetSpacesResponse))]
    public async Task<IActionResult> GetAllAsync()
    {
        var response = await _mediator.RequestAsync<GetSpacesRequest, GetSpacesResponse>(new GetSpacesRequest()).ConfigureAwait(false);

        return Ok(response);
    }

    [HttpGet("{id:int}")]
    [CanonicalRoute("GET", "{id:int}")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetSpaceResponse))]
    public async Task<IActionResult> GetByIdAsync(int id)
    {
        var response = await _mediator.RequestAsync<GetSpaceRequest, GetSpaceResponse>(new GetSpaceRequest { Id = id }).ConfigureAwait(false);

        return Ok(response);
    }

    [HttpPost("create")]
    [CanonicalRoute("POST", "", CreatedAt = nameof(GetByIdAsync))]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(CreateSpaceResponse))]
    public async Task<IActionResult> CreateAsync([FromBody] CreateSpaceCommand command)
    {
        var response = await _mediator.SendAsync<CreateSpaceCommand, CreateSpaceResponse>(command).ConfigureAwait(false);

        return Ok(response);
    }

    [HttpPost("update")]
    [CanonicalRoute("PUT", "{id:int}")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(UpdateSpaceResponse))]
    public async Task<IActionResult> UpdateAsync([FromBody] UpdateSpaceCommand command)
    {
        var response = await _mediator.SendAsync<UpdateSpaceCommand, UpdateSpaceResponse>(command).ConfigureAwait(false);

        return Ok(response);
    }

    [HttpPost("delete")]
    [CanonicalRoute("DELETE", "{id:int}")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(DeleteSpaceResponse))]
    public async Task<IActionResult> DeleteAsync([FromBody] DeleteSpaceCommand command)
    {
        var response = await _mediator.SendAsync<DeleteSpaceCommand, DeleteSpaceResponse>(command).ConfigureAwait(false);

        return Ok(response);
    }

    [HttpGet("{id:int}/managers")]
    [CanonicalRoute("GET", "{id:int}/managers")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetSpaceManagersResponse))]
    public async Task<IActionResult> GetManagersAsync(int id)
    {
        var response = await _mediator.RequestAsync<GetSpaceManagersRequest, GetSpaceManagersResponse>(new GetSpaceManagersRequest { SpaceId = id }).ConfigureAwait(false);

        return Ok(response);
    }

    [CanonicalRoute("GET", "")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(ListSpacesResponse))]
    public async Task<IActionResult> ListSpacesAsync([FromQuery] ListSpacesRequest request, CancellationToken cancellationToken)
    {
        var response = await _mediator.RequestAsync<ListSpacesRequest, ListSpacesResponse>(request, cancellationToken).ConfigureAwait(false);

        return Ok(response);
    }

    /// <summary>How long the space keeps the finished runs that published its apps; <c>Default</c>, 30 days, until somebody chooses.</summary>
    [CanonicalRoute("GET", "{spaceId:int}/app-run-retention-policy")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetAppRunRetentionResponse))]
    public async Task<IActionResult> GetAppRunRetentionAsync([FromRoute] int spaceId, CancellationToken cancellationToken)
    {
        var response = await _mediator.RequestAsync<GetAppRunRetentionRequest, GetAppRunRetentionResponse>(new GetAppRunRetentionRequest { SpaceId = spaceId }, cancellationToken).ConfigureAwait(false);

        return Ok(response);
    }

    /// <summary>Chooses how long the space keeps them. A shorter time deletes what is over it at the next clean-up, once a day.</summary>
    [CanonicalRoute("PUT", "{spaceId:int}/app-run-retention-policy")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(SaveAppRunRetentionResponse))]
    public async Task<IActionResult> SaveAppRunRetentionAsync([FromBody] SaveAppRunRetentionCommand command, CancellationToken cancellationToken)
    {
        var response = await _mediator.SendAsync<SaveAppRunRetentionCommand, SaveAppRunRetentionResponse>(command, cancellationToken).ConfigureAwait(false);

        return Ok(response);
    }
}
