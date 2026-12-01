using Squid.Api.Routing;
using Squid.Message.Commands.Deployments.Process.Step;
using Squid.Message.Requests.Deployments.Process.Step;

namespace Squid.Api.Controllers;

[ApiController]
[Route("api/deployment-steps")]
[CanonicalRoutes("2026-12-01", Resource = "deployment-processes")]
public class DeploymentStepController : ControllerBase
{
    private readonly IMediator _mediator;

    public DeploymentStepController(IMediator mediator)
    {
        _mediator = mediator;
    }

    [HttpPost("create")]
    [CanonicalRoute("POST", "{processId:int}/steps", CreatedAt = nameof(GetProcessStepAsync))]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(CreateDeploymentStepResponse))]
    public async Task<IActionResult> CreateDeploymentStepAsync([FromBody] CreateDeploymentStepCommand command)
    {
        var response = await _mediator.SendAsync<CreateDeploymentStepCommand, CreateDeploymentStepResponse>(command).ConfigureAwait(false);

        return Ok(response);
    }

    [HttpPost("update")]
    [CanonicalRoute("PUT", "{processId:int}/steps/{id:int}")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(UpdateDeploymentStepResponse))]
    public async Task<IActionResult> UpdateDeploymentStepAsync([FromBody] UpdateDeploymentStepCommand command)
    {
        var response = await _mediator.SendAsync<UpdateDeploymentStepCommand, UpdateDeploymentStepResponse>(command).ConfigureAwait(false);

        return Ok(response);
    }

    [HttpPost("reorder")]
    [SucceededBy(nameof(UpdateStepOrderAsync))]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(ReorderDeploymentStepsResponse))]
    public async Task<IActionResult> ReorderDeploymentStepsAsync([FromBody] ReorderDeploymentStepsCommand command)
    {
        var response = await _mediator.SendAsync<ReorderDeploymentStepsCommand, ReorderDeploymentStepsResponse>(command).ConfigureAwait(false);

        return Ok(response);
    }

    [CanonicalRoute("PUT", "{processId:int}/step-order")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(UpdateDeploymentStepOrderResponse))]
    public async Task<IActionResult> UpdateStepOrderAsync([FromBody] UpdateDeploymentStepOrderCommand command, CancellationToken cancellationToken)
    {
        var response = await _mediator.SendAsync<UpdateDeploymentStepOrderCommand, UpdateDeploymentStepOrderResponse>(command, cancellationToken).ConfigureAwait(false);

        return Ok(response);
    }

    [HttpPost("delete")]
    [CanonicalRoute("DELETE", "{processId:int}/steps/{id:int}")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(DeleteDeploymentStepResponse))]
    public async Task<IActionResult> DeleteDeploymentStepsAsync([FromBody] DeleteDeploymentStepCommand command)
    {
        var response = await _mediator.SendAsync<DeleteDeploymentStepCommand, DeleteDeploymentStepResponse>(command).ConfigureAwait(false);

        return Ok(response);
    }

    [HttpGet("list")]
    [SucceededBy(nameof(ListProcessStepsAsync))]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetDeploymentStepsResponse))]
    public async Task<IActionResult> GetDeploymentStepsAsync([FromQuery] GetDeploymentStepsRequest request)
    {
        var response = await _mediator.RequestAsync<GetDeploymentStepsRequest, GetDeploymentStepsResponse>(request).ConfigureAwait(false);

        return Ok(response);
    }

    [CanonicalRoute("GET", "{processId:int}/steps")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(ListDeploymentStepsResponse))]
    public async Task<IActionResult> ListProcessStepsAsync([FromQuery] ListDeploymentStepsRequest request, CancellationToken cancellationToken)
    {
        var response = await _mediator.RequestAsync<ListDeploymentStepsRequest, ListDeploymentStepsResponse>(request, cancellationToken).ConfigureAwait(false);

        return Ok(response);
    }

    [HttpGet("detail/{id:int}")]
    [SucceededBy(nameof(GetProcessStepAsync))]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetDeploymentStepResponse))]
    public async Task<IActionResult> GetDeploymentStepAsync(int id)
    {
        var request = new GetDeploymentStepRequest { Id = id };
        var response = await _mediator.RequestAsync<GetDeploymentStepRequest, GetDeploymentStepResponse>(request).ConfigureAwait(false);

        return Ok(response);
    }

    [CanonicalRoute("GET", "{processId:int}/steps/{id:int}")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetDeploymentStepResponse))]
    public async Task<IActionResult> GetProcessStepAsync([FromQuery] GetDeploymentStepRequest request, CancellationToken cancellationToken)
    {
        var response = await _mediator.RequestAsync<GetDeploymentStepRequest, GetDeploymentStepResponse>(request, cancellationToken).ConfigureAwait(false);

        return Ok(response);
    }
}
