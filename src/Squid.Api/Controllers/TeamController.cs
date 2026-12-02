using Squid.Api.Routing;
using Squid.Message.Commands.Authorization;
using Squid.Message.Commands.Teams;
using Squid.Message.Requests.Authorization;
using Squid.Message.Requests.Teams;

namespace Squid.Api.Controllers;

[ApiController]
[Route("api/teams")]
[CanonicalRoutes("2026-12-02")]
public class TeamController : ControllerBase
{
    private readonly IMediator _mediator;

    public TeamController(IMediator mediator)
    {
        _mediator = mediator;
    }

    [HttpPost("create")]
    [CanonicalRoute("POST", "", CreatedAt = nameof(GetByIdAsync))]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(CreateTeamResponse))]
    public async Task<IActionResult> CreateAsync([FromBody] CreateTeamCommand command)
    {
        var response = await _mediator.SendAsync<CreateTeamCommand, CreateTeamResponse>(command).ConfigureAwait(false);

        return Ok(response);
    }

    [HttpPost("update")]
    [CanonicalRoute("PUT", "{id:int}")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(UpdateTeamResponse))]
    public async Task<IActionResult> UpdateAsync([FromBody] UpdateTeamCommand command)
    {
        var response = await _mediator.SendAsync<UpdateTeamCommand, UpdateTeamResponse>(command).ConfigureAwait(false);

        return Ok(response);
    }

    [HttpPost("delete")]
    [CanonicalRoute("DELETE", "{id:int}")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(DeleteTeamResponse))]
    public async Task<IActionResult> DeleteAsync([FromBody] DeleteTeamCommand command)
    {
        var response = await _mediator.SendAsync<DeleteTeamCommand, DeleteTeamResponse>(command).ConfigureAwait(false);

        return Ok(response);
    }

    [HttpGet("list")]
    [SucceededBy(nameof(ListTeamsAsync))]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetTeamsResponse))]
    public async Task<IActionResult> GetAllAsync([FromQuery] GetTeamsRequest request)
    {
        var response = await _mediator.RequestAsync<GetTeamsRequest, GetTeamsResponse>(request).ConfigureAwait(false);

        return Ok(response);
    }

    [HttpGet("{id:int}")]
    [CanonicalRoute("GET", "{id:int}")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetTeamResponse))]
    public async Task<IActionResult> GetByIdAsync(int id)
    {
        var response = await _mediator.RequestAsync<GetTeamRequest, GetTeamResponse>(new GetTeamRequest { Id = id }).ConfigureAwait(false);

        return Ok(response);
    }

    [HttpPost("{id:int}/members/add")]
    [CanonicalRoute("POST", "{id:int}/members")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(AddTeamMemberResponse))]
    public async Task<IActionResult> AddMemberAsync(int id, [FromBody] AddTeamMemberCommand command)
    {
        command.TeamId = id;

        var response = await _mediator.SendAsync<AddTeamMemberCommand, AddTeamMemberResponse>(command).ConfigureAwait(false);

        return Ok(response);
    }

    [HttpPost("{id:int}/members/remove")]
    [CanonicalRoute("DELETE", "{id:int}/members/{userId:int}")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(RemoveTeamMemberResponse))]
    public async Task<IActionResult> RemoveMemberAsync(int id, [FromBody] RemoveTeamMemberCommand command)
    {
        command.TeamId = id;

        var response = await _mediator.SendAsync<RemoveTeamMemberCommand, RemoveTeamMemberResponse>(command).ConfigureAwait(false);

        return Ok(response);
    }

    [HttpGet("{id:int}/members")]
    [SucceededBy(nameof(ListMembersAsync))]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetTeamMembersResponse))]
    public async Task<IActionResult> GetMembersAsync(int id)
    {
        var response = await _mediator.RequestAsync<GetTeamMembersRequest, GetTeamMembersResponse>(new GetTeamMembersRequest { TeamId = id }).ConfigureAwait(false);

        return Ok(response);
    }

    [HttpGet("{id:int}/roles")]
    [SucceededBy(nameof(ListRoleAssignmentsAsync))]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetTeamRolesResponse))]
    public async Task<IActionResult> GetRolesAsync(int id)
    {
        var response = await _mediator.RequestAsync<GetTeamRolesRequest, GetTeamRolesResponse>(new GetTeamRolesRequest { TeamId = id }).ConfigureAwait(false);

        return Ok(response);
    }

    [HttpPost("{id:int}/roles/assign")]
    [CanonicalRoute("POST", "{id:int}/role-assignments")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(AssignRoleToTeamResponse))]
    public async Task<IActionResult> AssignRoleAsync(int id, [FromBody] AssignRoleToTeamCommand command)
    {
        command.TeamId = id;

        var response = await _mediator.SendAsync<AssignRoleToTeamCommand, AssignRoleToTeamResponse>(command).ConfigureAwait(false);

        return Ok(response);
    }

    [HttpPost("{id:int}/roles/remove")]
    [SucceededBy(nameof(DeleteRoleAssignmentAsync))]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(RemoveRoleFromTeamResponse))]
    public async Task<IActionResult> RemoveRoleAsync(int id, [FromBody] RemoveRoleFromTeamCommand command)
    {
        command.TeamId = id;

        var response = await _mediator.SendAsync<RemoveRoleFromTeamCommand, RemoveRoleFromTeamResponse>(command).ConfigureAwait(false);

        return Ok(response);
    }

    [HttpPost("{id:int}/roles/{scopedRoleId:int}/scope")]
    [CanonicalRoute("PUT", "{id:int}/role-assignments/{scopedRoleId:int}/scope")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(UpdateRoleScopeResponse))]
    public async Task<IActionResult> UpdateRoleScopeAsync(int id, int scopedRoleId, [FromBody] UpdateRoleScopeCommand command)
    {
        command.TeamId = id;
        command.ScopedUserRoleId = scopedRoleId;

        var response = await _mediator.SendAsync<UpdateRoleScopeCommand, UpdateRoleScopeResponse>(command).ConfigureAwait(false);

        return Ok(response);
    }

    [CanonicalRoute("GET", "")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(ListTeamsResponse))]
    public async Task<IActionResult> ListTeamsAsync([FromQuery] ListTeamsRequest request, CancellationToken cancellationToken)
    {
        var response = await _mediator.RequestAsync<ListTeamsRequest, ListTeamsResponse>(request, cancellationToken).ConfigureAwait(false);

        return Ok(response);
    }

    [CanonicalRoute("GET", "{id:int}/members")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(ListTeamMembersResponse))]
    public async Task<IActionResult> ListMembersAsync([FromQuery] ListTeamMembersRequest request, CancellationToken cancellationToken)
    {
        var response = await _mediator.RequestAsync<ListTeamMembersRequest, ListTeamMembersResponse>(request, cancellationToken).ConfigureAwait(false);

        return Ok(response);
    }

    // A team's role assignments, whichever space each grants in: assignments are managed with their team.
    [CanonicalRoute("GET", "{id:int}/role-assignments")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(ListTeamRoleAssignmentsResponse))]
    public async Task<IActionResult> ListRoleAssignmentsAsync([FromQuery] ListTeamRoleAssignmentsRequest request, CancellationToken cancellationToken)
    {
        var response = await _mediator.RequestAsync<ListTeamRoleAssignmentsRequest, ListTeamRoleAssignmentsResponse>(request, cancellationToken).ConfigureAwait(false);

        return Ok(response);
    }

    // Only an assignment of the team the URL names is removed; the legacy route removes any assignment by id.
    [CanonicalRoute("DELETE", "{id:int}/role-assignments/{scopedRoleId:int}")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(DeleteTeamRoleAssignmentResponse))]
    public async Task<IActionResult> DeleteRoleAssignmentAsync([FromQuery] DeleteTeamRoleAssignmentCommand command, CancellationToken cancellationToken)
    {
        var response = await _mediator.SendAsync<DeleteTeamRoleAssignmentCommand, DeleteTeamRoleAssignmentResponse>(command, cancellationToken).ConfigureAwait(false);

        return Ok(response);
    }
}
