using Squid.Api.Routing;
using Squid.Message.Commands.Deployments.Project;
using Squid.Message.Requests.Deployments.Project;

namespace Squid.Api.Controllers;

[ApiController]
[Route("api/projects")]
[CanonicalRoutes("2026-12-01")]
public class ProjectController : ControllerBase
{
    private readonly IMediator _mediator;

    public ProjectController(IMediator mediator)
    {
        _mediator = mediator;
    }

    [HttpPost("create")]
    [CanonicalRoute("POST", "", CreatedAt = nameof(GetProjectAsync))]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(CreateProjectResponse))]
    public async Task<IActionResult> CreateProjectAsync([FromBody] CreateProjectCommand command)
    {
        var response = await _mediator.SendAsync<CreateProjectCommand, CreateProjectResponse>(command).ConfigureAwait(false);

        return Ok(response);
    }

    [HttpPost("update")]
    [CanonicalRoute("PUT", "{id:int}")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(UpdateProjectResponse))]
    public async Task<IActionResult> UpdateProjectAsync([FromBody] UpdateProjectCommand command)
    {
        var response = await _mediator.SendAsync<UpdateProjectCommand, UpdateProjectResponse>(command).ConfigureAwait(false);

        return Ok(response);
    }

    [HttpPost("delete")]
    [CanonicalRoute("DELETE", "{id:int}")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(DeleteProjectsResponse))]
    public async Task<IActionResult> DeleteProjectsAsync([FromBody] DeleteProjectsCommand command)
    {
        var response = await _mediator.SendAsync<DeleteProjectsCommand, DeleteProjectsResponse>(command).ConfigureAwait(false);

        return Ok(response);
    }

    [HttpGet("list")]
    [SucceededBy(nameof(ListProjectsAsync))]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetProjectsResponse))]
    public async Task<IActionResult> GetProjectsAsync([FromQuery] GetProjectsRequest request)
    {
        var response = await _mediator.RequestAsync<GetProjectsRequest, GetProjectsResponse>(request).ConfigureAwait(false);

        return Ok(response);
    }

    [CanonicalRoute("GET", "")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(ListProjectsResponse))]
    public async Task<IActionResult> ListProjectsAsync([FromQuery] ListProjectsRequest request, CancellationToken cancellationToken)
    {
        var response = await _mediator.RequestAsync<ListProjectsRequest, ListProjectsResponse>(request, cancellationToken).ConfigureAwait(false);

        return Ok(response);
    }

    [HttpGet("detail/{id:int}")]
    [CanonicalRoute("GET", "{id:int}", NotFoundWhenNull = true)]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetProjectResponse))]
    public async Task<IActionResult> GetProjectAsync(int id)
    {
        var request = new GetProjectRequest { Id = id };
        var response = await _mediator.RequestAsync<GetProjectRequest, GetProjectResponse>(request).ConfigureAwait(false);

        return Ok(response);
    }

    [HttpGet("{id:int}/deployment-settings")]
    [CanonicalRoute("GET", "{id:int}/deployment-settings")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetDeploymentSettingsResponse))]
    public async Task<IActionResult> GetDeploymentSettingsAsync(int id)
    {
        var request = new GetDeploymentSettingsRequest { ProjectId = id };
        var response = await _mediator.RequestAsync<GetDeploymentSettingsRequest, GetDeploymentSettingsResponse>(request).ConfigureAwait(false);

        return Ok(response);
    }

    [HttpPost("{id:int}/deployment-settings")]
    [CanonicalRoute("PUT", "{id:int}/deployment-settings")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(SaveDeploymentSettingsResponse))]
    public async Task<IActionResult> SaveDeploymentSettingsAsync(int id, [FromBody] SaveDeploymentSettingsCommand command)
    {
        command.ProjectId = id;
        var response = await _mediator.SendAsync<SaveDeploymentSettingsCommand, SaveDeploymentSettingsResponse>(command).ConfigureAwait(false);

        return Ok(response);
    }

    // For a page to leave out what the caller may not do here.
    [CanonicalRoute("GET", "{id:int}/my-permissions")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetMyProjectPermissionsResponse))]
    public async Task<IActionResult> GetMyProjectPermissionsAsync([FromRoute] int id, CancellationToken cancellationToken)
    {
        var response = await _mediator.RequestAsync<GetMyProjectPermissionsRequest, GetMyProjectPermissionsResponse>(new GetMyProjectPermissionsRequest { ProjectId = id }, cancellationToken).ConfigureAwait(false);

        return Ok(response);
    }

    [CanonicalRoute("GET", "{id:int}/access")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetProjectAccessResponse))]
    public async Task<IActionResult> GetProjectAccessAsync([FromRoute] int id, CancellationToken cancellationToken)
    {
        var response = await _mediator.RequestAsync<GetProjectAccessRequest, GetProjectAccessResponse>(new GetProjectAccessRequest { ProjectId = id }, cancellationToken).ConfigureAwait(false);

        return Ok(response);
    }

    [CanonicalRoute("PUT", "{id:int}/access")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(UpdateProjectAccessResponse))]
    public async Task<IActionResult> UpdateProjectAccessAsync([FromRoute] int id, [FromBody] UpdateProjectAccessCommand command, CancellationToken cancellationToken)
    {
        command.ProjectId = id;
        var response = await _mediator.SendAsync<UpdateProjectAccessCommand, UpdateProjectAccessResponse>(command, cancellationToken).ConfigureAwait(false);

        return Ok(response);
    }

    // The roles held on this project alone, by people and by teams; those that reach it through the space or a group are managed with their team.
    [CanonicalRoute("GET", "{id:int}/access/roles")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(ListProjectRolesResponse))]
    public async Task<IActionResult> ListProjectRolesAsync([FromQuery] ListProjectRolesRequest request, CancellationToken cancellationToken)
    {
        var response = await _mediator.RequestAsync<ListProjectRolesRequest, ListProjectRolesResponse>(request, cancellationToken).ConfigureAwait(false);

        return Ok(response);
    }

    [CanonicalRoute("GET", "{id:int}/access/available-roles")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetAvailableProjectRolesResponse))]
    public async Task<IActionResult> GetAvailableProjectRolesAsync([FromRoute] int id, CancellationToken cancellationToken)
    {
        var response = await _mediator.RequestAsync<GetAvailableProjectRolesRequest, GetAvailableProjectRolesResponse>(new GetAvailableProjectRolesRequest { ProjectId = id }, cancellationToken).ConfigureAwait(false);

        return Ok(response);
    }

    [CanonicalRoute("GET", "{id:int}/access/candidates")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(ListProjectAccessCandidatesResponse))]
    public async Task<IActionResult> ListProjectAccessCandidatesAsync([FromQuery] ListProjectAccessCandidatesRequest request, CancellationToken cancellationToken)
    {
        var response = await _mediator.RequestAsync<ListProjectAccessCandidatesRequest, ListProjectAccessCandidatesResponse>(request, cancellationToken).ConfigureAwait(false);

        return Ok(response);
    }

    [CanonicalRoute("GET", "{id:int}/access/people")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(ListProjectPeopleResponse))]
    public async Task<IActionResult> ListProjectPeopleAsync([FromQuery] ListProjectPeopleRequest request, CancellationToken cancellationToken)
    {
        var response = await _mediator.RequestAsync<ListProjectPeopleRequest, ListProjectPeopleResponse>(request, cancellationToken).ConfigureAwait(false);

        return Ok(response);
    }

    // What setting the access of the project to the given value would change, before it is set.
    [CanonicalRoute("GET", "{id:int}/access/changes")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(ListProjectAccessChangesResponse))]
    public async Task<IActionResult> ListProjectAccessChangesAsync([FromQuery] ListProjectAccessChangesRequest request, CancellationToken cancellationToken)
    {
        var response = await _mediator.RequestAsync<ListProjectAccessChangesRequest, ListProjectAccessChangesResponse>(request, cancellationToken).ConfigureAwait(false);

        return Ok(response);
    }

    [CanonicalRoute("POST", "{id:int}/access/roles")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(AddProjectRolesResponse))]
    public async Task<IActionResult> AddProjectRolesAsync([FromRoute] int id, [FromBody] AddProjectRolesCommand command, CancellationToken cancellationToken)
    {
        command.ProjectId = id;
        var response = await _mediator.SendAsync<AddProjectRolesCommand, AddProjectRolesResponse>(command, cancellationToken).ConfigureAwait(false);

        return Ok(response);
    }

    [CanonicalRoute("PUT", "{id:int}/access/roles/{projectRoleId:int}")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(UpdateProjectRoleResponse))]
    public async Task<IActionResult> UpdateProjectRoleAsync([FromRoute] int id, [FromRoute] int projectRoleId, [FromBody] UpdateProjectRoleCommand command, CancellationToken cancellationToken)
    {
        command.ProjectId = id;
        command.ProjectRoleId = projectRoleId;
        var response = await _mediator.SendAsync<UpdateProjectRoleCommand, UpdateProjectRoleResponse>(command, cancellationToken).ConfigureAwait(false);

        return Ok(response);
    }

    [CanonicalRoute("DELETE", "{id:int}/access/roles/{projectRoleId:int}")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(DeleteProjectRoleResponse))]
    public async Task<IActionResult> DeleteProjectRoleAsync([FromRoute] int id, [FromRoute] int projectRoleId, CancellationToken cancellationToken)
    {
        var response = await _mediator.SendAsync<DeleteProjectRoleCommand, DeleteProjectRoleResponse>(new DeleteProjectRoleCommand { ProjectId = id, ProjectRoleId = projectRoleId }, cancellationToken).ConfigureAwait(false);

        return Ok(response);
    }

    [HttpGet("summaries")]
    [CanonicalRoute("GET", "/api/v2/project-summaries")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetProjectSummariesResponse))]
    public async Task<IActionResult> GetProjectSummariesAsync([FromQuery] GetProjectSummariesRequest request)
    {
        var response = await _mediator.RequestAsync<GetProjectSummariesRequest, GetProjectSummariesResponse>(request).ConfigureAwait(false);

        return Ok(response);
    }

    [HttpGet("{projectId:int}/progression")]
    [CanonicalRoute("GET", "{projectId:int}/progression")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetProjectProgressionResponse))]
    public async Task<IActionResult> GetProjectProgressionAsync([FromRoute] int projectId, [FromQuery] GetProjectProgressionRequest request)
    {
        request.ProjectId = projectId;

        var response = await _mediator.RequestAsync<GetProjectProgressionRequest, GetProjectProgressionResponse>(request).ConfigureAwait(false);

        return Ok(response);
    }
}
