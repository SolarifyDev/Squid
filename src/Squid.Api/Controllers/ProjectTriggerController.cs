using Microsoft.AspNetCore.Authorization;
using Squid.Api.Routing;
using Squid.Message.Commands.ProjectTriggers;
using Squid.Message.Requests.ProjectTriggers;

namespace Squid.Api.Controllers;

[Authorize]
[ApiController]
[Route("api/project-triggers")]
[CanonicalRoutes("2026-11-30")]
public class ProjectTriggerController : ControllerBase
{
    private readonly IMediator _mediator;

    public ProjectTriggerController(IMediator mediator)
    {
        _mediator = mediator;
    }

    [CanonicalRoute("POST", "", CreatedAt = nameof(GetProjectTriggerAsync))]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(CreateProjectTriggerResponse))]
    public async Task<IActionResult> CreateProjectTriggerAsync([FromBody] CreateProjectTriggerCommand command, CancellationToken cancellationToken)
    {
        var response = await _mediator.SendAsync<CreateProjectTriggerCommand, CreateProjectTriggerResponse>(command, cancellationToken).ConfigureAwait(false);

        return Ok(response);
    }

    [CanonicalRoute("PUT", "{id:int}")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(UpdateProjectTriggerResponse))]
    public async Task<IActionResult> UpdateProjectTriggerAsync([FromBody] UpdateProjectTriggerCommand command, CancellationToken cancellationToken)
    {
        var response = await _mediator.SendAsync<UpdateProjectTriggerCommand, UpdateProjectTriggerResponse>(command, cancellationToken).ConfigureAwait(false);

        return Ok(response);
    }

    [CanonicalRoute("POST", "{id:int}/enable")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(EnableProjectTriggerResponse))]
    public async Task<IActionResult> EnableProjectTriggerAsync([FromBody] EnableProjectTriggerCommand command, CancellationToken cancellationToken)
    {
        var response = await _mediator.SendAsync<EnableProjectTriggerCommand, EnableProjectTriggerResponse>(command, cancellationToken).ConfigureAwait(false);

        return Ok(response);
    }

    [CanonicalRoute("POST", "{id:int}/disable")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(DisableProjectTriggerResponse))]
    public async Task<IActionResult> DisableProjectTriggerAsync([FromBody] DisableProjectTriggerCommand command, CancellationToken cancellationToken)
    {
        var response = await _mediator.SendAsync<DisableProjectTriggerCommand, DisableProjectTriggerResponse>(command, cancellationToken).ConfigureAwait(false);

        return Ok(response);
    }

    [CanonicalRoute("DELETE", "{id:int}")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(DeleteProjectTriggerResponse))]
    public async Task<IActionResult> DeleteProjectTriggerAsync([FromQuery] DeleteProjectTriggerCommand command, CancellationToken cancellationToken)
    {
        var response = await _mediator.SendAsync<DeleteProjectTriggerCommand, DeleteProjectTriggerResponse>(command, cancellationToken).ConfigureAwait(false);

        return Ok(response);
    }

    [CanonicalRoute("GET", "")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetProjectTriggersResponse))]
    public async Task<IActionResult> GetProjectTriggersAsync([FromQuery] GetProjectTriggersRequest request, CancellationToken cancellationToken)
    {
        var response = await _mediator.RequestAsync<GetProjectTriggersRequest, GetProjectTriggersResponse>(request, cancellationToken).ConfigureAwait(false);

        return Ok(response);
    }

    [CanonicalRoute("GET", "{id:int}")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetProjectTriggerResponse))]
    public async Task<IActionResult> GetProjectTriggerAsync([FromRoute] int? id, [FromQuery] GetProjectTriggerRequest request, CancellationToken cancellationToken)
    {
        // Canonical callers put the trigger in the path; the legacy route keeps binding it from the query string.
        if (id is int routeId) request.TriggerId = routeId;

        var response = await _mediator.RequestAsync<GetProjectTriggerRequest, GetProjectTriggerResponse>(request, cancellationToken).ConfigureAwait(false);

        return Ok(response);
    }

    [CanonicalRoute("GET", "{id:int}/history")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetProjectTriggerHistoryResponse))]
    public async Task<IActionResult> GetProjectTriggerHistoryAsync([FromQuery] GetProjectTriggerHistoryRequest request, CancellationToken cancellationToken)
    {
        var response = await _mediator.RequestAsync<GetProjectTriggerHistoryRequest, GetProjectTriggerHistoryResponse>(request, cancellationToken).ConfigureAwait(false);

        return Ok(response);
    }

    [CanonicalRoute("GET", "types")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetProjectTriggerTypesResponse))]
    public async Task<IActionResult> GetProjectTriggerTypesAsync([FromQuery] GetProjectTriggerTypesRequest request, CancellationToken cancellationToken)
    {
        var response = await _mediator.RequestAsync<GetProjectTriggerTypesRequest, GetProjectTriggerTypesResponse>(request, cancellationToken).ConfigureAwait(false);

        return Ok(response);
    }

    // The sources belong to the project's deployment process, so the canonical route lives under the project.
    [CanonicalRoute("GET", "/api/v2/projects/{projectId:int}/git-trigger-sources")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetGitTriggerSourcesResponse))]
    public async Task<IActionResult> GetGitTriggerSourcesAsync(
        [FromRoute] int projectId, [FromQuery] GetGitTriggerSourcesRequest request,
        [FromHeader(Name = "X-Space-Id")] int? spaceId, CancellationToken cancellationToken)
    {
        request.ProjectId = projectId;
        if (spaceId.HasValue) request.SpaceId = spaceId;
        var response = await _mediator.RequestAsync<GetGitTriggerSourcesRequest, GetGitTriggerSourcesResponse>(request, cancellationToken).ConfigureAwait(false);

        return Ok(response);
    }
}
