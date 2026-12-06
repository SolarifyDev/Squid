using Squid.Api.Routing;
using Squid.Message.Commands.Deployments.ExternalFeed;
using Squid.Message.Requests.Deployments.ExternalFeed;

namespace Squid.Api.Controllers;

[ApiController]
[Route("api/external-feeds")]
[CanonicalRoutes("2026-12-02")]
public class ExternalFeedController : ControllerBase
{
    private readonly IMediator _mediator;

    public ExternalFeedController(IMediator mediator)
    {
        _mediator = mediator;
    }

    [HttpPost("create")]
    [CanonicalRoute("POST", "", CreatedAt = nameof(GetExternalFeedAsync))]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(CreateExternalFeedResponse))]
    public async Task<IActionResult> CreateExternalFeedAsync([FromBody] CreateExternalFeedCommand command)
    {
        var response = await _mediator.SendAsync<CreateExternalFeedCommand, CreateExternalFeedResponse>(command).ConfigureAwait(false);

        return Ok(response);
    }

    [HttpPost("update")]
    [CanonicalRoute("PUT", "{id:int}")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(UpdateExternalFeedResponse))]
    public async Task<IActionResult> UpdateExternalFeedAsync([FromBody] UpdateExternalFeedCommand command)
    {
        var response = await _mediator.SendAsync<UpdateExternalFeedCommand, UpdateExternalFeedResponse>(command).ConfigureAwait(false);

        return Ok(response);
    }

    [HttpPost("delete")]
    [CanonicalRoute("DELETE", "{id:int}")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(DeleteExternalFeedsResponse))]
    public async Task<IActionResult> DeleteExternalFeedsAsync([FromBody] DeleteExternalFeedsCommand command)
    {
        var response = await _mediator.SendAsync<DeleteExternalFeedsCommand, DeleteExternalFeedsResponse>(command).ConfigureAwait(false);

        return Ok(response);
    }

    [HttpGet("list")]
    [SucceededBy(nameof(ListExternalFeedsAsync))]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetExternalFeedsResponse))]
    public async Task<IActionResult> GetExternalFeedsAsync([FromQuery] GetExternalFeedsRequest request)
    {
        var response = await _mediator.RequestAsync<GetExternalFeedsRequest, GetExternalFeedsResponse>(request).ConfigureAwait(false);

        return Ok(response);
    }

    [CanonicalRoute("GET", "")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(ExternalFeedListResponse))]
    public async Task<IActionResult> ListExternalFeedsAsync([FromQuery] ExternalFeedListRequest request)
    {
        var response = await _mediator.RequestAsync<ExternalFeedListRequest, ExternalFeedListResponse>(request).ConfigureAwait(false);

        return Ok(response);
    }

    [CanonicalRoute("GET", "{id:int}")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetExternalFeedResponse))]
    public async Task<IActionResult> GetExternalFeedAsync([FromQuery] GetExternalFeedRequest request)
    {
        var response = await _mediator.RequestAsync<GetExternalFeedRequest, GetExternalFeedResponse>(request).ConfigureAwait(false);

        return Ok(response);
    }

    [HttpPost("test")]
    [CanonicalRoute("POST", "{id:int}/connection-tests")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(TestExternalFeedResponse))]
    public async Task<IActionResult> TestExternalFeedAsync([FromBody] TestExternalFeedCommand command)
    {
        var response = await _mediator.SendAsync<TestExternalFeedCommand, TestExternalFeedResponse>(command).ConfigureAwait(false);

        return Ok(response);
    }

    [HttpGet("search-packages")]
    [CanonicalRoute("GET", "{feedId:int}/packages")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(SearchFeedPackagesResponse))]
    public async Task<IActionResult> SearchFeedPackagesAsync([FromQuery] SearchFeedPackagesRequest request)
    {
        var response = await _mediator.RequestAsync<SearchFeedPackagesRequest, SearchFeedPackagesResponse>(request).ConfigureAwait(false);

        return Ok(response);
    }

    [HttpGet("package-versions")]
    [CanonicalRoute("GET", "{feedId:int}/packages/{packageId}/versions")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(SearchFeedPackageVersionsResponse))]
    public async Task<IActionResult> SearchFeedPackageVersionsAsync([FromQuery] SearchFeedPackageVersionsRequest request)
    {
        var response = await _mediator.RequestAsync<SearchFeedPackageVersionsRequest, SearchFeedPackageVersionsResponse>(request).ConfigureAwait(false);

        return Ok(response);
    }

    [HttpPost("package-notes")]
    [CanonicalRoute("GET", "package-notes")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetPackageNotesResponse))]
    public async Task<IActionResult> GetPackageNotesAsync([FromBody] GetPackageNotesRequest request)
    {
        var response = await _mediator.RequestAsync<GetPackageNotesRequest, GetPackageNotesResponse>(request).ConfigureAwait(false);

        return Ok(response);
    }
}
