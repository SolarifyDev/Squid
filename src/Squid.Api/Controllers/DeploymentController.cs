using Squid.Api.Routing;
using Squid.Message.Commands.Deployments.Deployment;
using Squid.Message.Requests.Deployments.Deployment;

namespace Squid.Api.Controllers;

[ApiController]
[Route("api/deployments")]
[CanonicalRoutes("2026-12-01")]
public class DeploymentController : ControllerBase
{
    private readonly IMediator _mediator;

    public DeploymentController(IMediator mediator)
    {
        _mediator = mediator;
    }

    [HttpPost("create")]
    [CanonicalRoute("POST", "", CreatedAt = nameof(GetDeploymentAsync))]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(CreateDeploymentResponse))]
    public async Task<IActionResult> CreateDeploymentAsync([FromBody] CreateDeploymentCommand command)
    {
        var response = await _mediator.SendAsync<CreateDeploymentCommand, CreateDeploymentResponse>(command).ConfigureAwait(false);

        return Ok(response);
    }

    [HttpPost("rollback")]
    [CanonicalRoute("POST", "rollbacks", CreatedAt = nameof(GetDeploymentAsync))]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(RollbackDeploymentResponse))]
    public async Task<IActionResult> RollbackDeploymentAsync([FromBody] RollbackDeploymentCommand command)
    {
        var response = await _mediator.SendAsync<RollbackDeploymentCommand, RollbackDeploymentResponse>(command).ConfigureAwait(false);

        return Ok(response);
    }

    [HttpPost("preview")]
    [SucceededBy(nameof(GetPreviewAsync))]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(PreviewDeploymentResponse))]
    public async Task<IActionResult> PreviewDeploymentAsync([FromBody] PreviewDeploymentRequest request)
    {
        var response = await _mediator.RequestAsync<PreviewDeploymentRequest, PreviewDeploymentResponse>(request).ConfigureAwait(false);

        return Ok(response);
    }

    [CanonicalRoute("GET", "preview")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetDeploymentPreviewResponse))]
    public async Task<IActionResult> GetPreviewAsync([FromQuery] GetDeploymentPreviewRequest request)
    {
        var response = await _mediator.RequestAsync<GetDeploymentPreviewRequest, GetDeploymentPreviewResponse>(request).ConfigureAwait(false);

        return Ok(response);
    }

    [HttpGet("{id:int}")]
    [CanonicalRoute("GET", "{id:int}")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetDeploymentResponse))]
    public async Task<IActionResult> GetDeploymentAsync(int id, [FromQuery] bool? verbose = null, [FromQuery] int? tail = null)
    {
        var request = new GetDeploymentRequest { Id = id, Verbose = verbose, Tail = tail };

        var response = await _mediator.RequestAsync<GetDeploymentRequest, GetDeploymentResponse>(request).ConfigureAwait(false);

        return Ok(response);
    }
}
