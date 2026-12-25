using Microsoft.AspNetCore.Authorization;
using Squid.Api.Routing;
using Squid.Message.Requests.ProjectTriggers;

namespace Squid.Api.Controllers;

/// <summary>
/// The project deployment trigger catalog, canonical only: <c>api/v2/project-trigger-types</c> and
/// <c>api/v2/project-trigger-types/{triggerType}/{actionType}</c> (404 for unknown or unregistered combinations).
/// </summary>
[Authorize]
[ApiController]
[Route("api/project-trigger-types")]
[CanonicalRoutes("2026-12-14")]
public class ProjectTriggerTypeController : ControllerBase
{
    private readonly IMediator _mediator;

    public ProjectTriggerTypeController(IMediator mediator)
    {
        _mediator = mediator;
    }

    [CanonicalRoute("GET", "")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(ListProjectTriggerTypesResponse))]
    public async Task<IActionResult> ListProjectTriggerTypesAsync([FromQuery] ListProjectTriggerTypesRequest request, CancellationToken cancellationToken)
    {
        var response = await _mediator.RequestAsync<ListProjectTriggerTypesRequest, ListProjectTriggerTypesResponse>(request, cancellationToken).ConfigureAwait(false);

        return Ok(response);
    }

    [CanonicalRoute("GET", "{triggerType}/{actionType}", NotFoundWhenNull = true)]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetProjectTriggerTypeResponse))]
    public async Task<IActionResult> GetProjectTriggerTypeAsync([FromQuery] GetProjectTriggerTypeRequest request, CancellationToken cancellationToken)
    {
        var response = await _mediator.RequestAsync<GetProjectTriggerTypeRequest, GetProjectTriggerTypeResponse>(request, cancellationToken).ConfigureAwait(false);

        return Ok(response);
    }
}
