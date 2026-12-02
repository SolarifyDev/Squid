using Squid.Api.Routing;
using Squid.Message.Commands.Deployments.ProjectGroup;
using Squid.Message.Requests.Deployments.ProjectGroup;

namespace Squid.Api.Controllers;

[ApiController]
[Route("api/project-groups")]
[CanonicalRoutes("2026-12-01")]
public class ProjectGroupController : ControllerBase
{
    private readonly IMediator _mediator;

    public ProjectGroupController(IMediator mediator)
    {
        _mediator = mediator;
    }

    [HttpPost("create")]
    [CanonicalRoute("POST", "", CreatedAt = nameof(GetProjectGroupAsync))]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(CreateProjectGroupResponse))]
    public async Task<IActionResult> CreateProjectGroupAsync([FromBody] CreateProjectGroupCommand command)
    {
        var response = await _mediator.SendAsync<CreateProjectGroupCommand, CreateProjectGroupResponse>(command).ConfigureAwait(false);

        return Ok(response);
    }

    [HttpPost("update")]
    [CanonicalRoute("PUT", "{id:int}")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(UpdateProjectGroupResponse))]
    public async Task<IActionResult> UpdateProjectGroupAsync([FromBody] UpdateProjectGroupCommand command)
    {
        var response = await _mediator.SendAsync<UpdateProjectGroupCommand, UpdateProjectGroupResponse>(command).ConfigureAwait(false);

        return Ok(response);
    }

    [HttpPost("delete")]
    [CanonicalRoute("DELETE", "{id:int}")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(DeleteProjectGroupsResponse))]
    public async Task<IActionResult> DeleteProjectGroupsAsync([FromBody] DeleteProjectGroupsCommand command)
    {
        var response = await _mediator.SendAsync<DeleteProjectGroupsCommand, DeleteProjectGroupsResponse>(command).ConfigureAwait(false);

        return Ok(response);
    }

    [HttpGet("list")]
    [SucceededBy(nameof(ListProjectGroupsAsync))]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetProjectGroupsResponse))]
    public async Task<IActionResult> GetProjectGroupsAsync([FromQuery] GetProjectGroupsRequest request)
    {
        var response = await _mediator.RequestAsync<GetProjectGroupsRequest, GetProjectGroupsResponse>(request).ConfigureAwait(false);

        return Ok(response);
    }

    [CanonicalRoute("GET", "")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(ListProjectGroupsResponse))]
    public async Task<IActionResult> ListProjectGroupsAsync([FromQuery] ListProjectGroupsRequest request, CancellationToken cancellationToken)
    {
        var response = await _mediator.RequestAsync<ListProjectGroupsRequest, ListProjectGroupsResponse>(request, cancellationToken).ConfigureAwait(false);

        return Ok(response);
    }

    [CanonicalRoute("GET", "{id:int}", NotFoundWhenNull = true)]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetProjectGroupResponse))]
    public async Task<IActionResult> GetProjectGroupAsync([FromQuery] GetProjectGroupRequest request, CancellationToken cancellationToken)
    {
        var response = await _mediator.RequestAsync<GetProjectGroupRequest, GetProjectGroupResponse>(request, cancellationToken).ConfigureAwait(false);

        return Ok(response);
    }
}
