using Squid.Api.Routing;
using Squid.Message.Requests.Deployments.Process;

namespace Squid.Api.Controllers;

[ApiController]
[Route("api/deployment-processes")]
[CanonicalRoutes("2026-12-01")]
public class DeploymentProcessController : ControllerBase
{
    private readonly IMediator _mediator;

    public DeploymentProcessController(IMediator mediator)
    {
        _mediator = mediator;
    }

    [HttpGet("list")]
    [SucceededBy(nameof(ListDeploymentProcessesAsync))]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetDeploymentProcessesResponse))]
    public async Task<IActionResult> GetDeploymentProcessesAsync([FromQuery] GetDeploymentProcessesRequest request)
    {
        var response = await _mediator.RequestAsync<GetDeploymentProcessesRequest, GetDeploymentProcessesResponse>(request).ConfigureAwait(false);

        return Ok(response);
    }

    [CanonicalRoute("GET", "")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(ListDeploymentProcessesResponse))]
    public async Task<IActionResult> ListDeploymentProcessesAsync([FromQuery] ListDeploymentProcessesRequest request, CancellationToken cancellationToken)
    {
        var response = await _mediator.RequestAsync<ListDeploymentProcessesRequest, ListDeploymentProcessesResponse>(request, cancellationToken).ConfigureAwait(false);

        return Ok(response);
    }

    [HttpGet("detail/{id:int}")]
    [SucceededBy(nameof(GetDeploymentProcessAsync))]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetDeploymentProcessResponse))]
    public async Task<IActionResult> GetLegacyDeploymentProcessAsync(int id, CancellationToken cancellationToken = default)
    {
        var request = new GetDeploymentProcessRequest { Id = id };
        var response = await _mediator.RequestAsync<GetDeploymentProcessRequest, GetDeploymentProcessResponse>(request, cancellationToken).ConfigureAwait(false);

        return Ok(response);
    }

    [CanonicalRoute("GET", "{id:int}")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetDeploymentProcessResponse))]
    public async Task<IActionResult> GetDeploymentProcessAsync(
        [FromRoute] int id,
        [FromQuery] GetDeploymentProcessRequest request,
        CancellationToken cancellationToken = default)
    {
        request ??= new GetDeploymentProcessRequest();
        request.Id = id;

        var response = await _mediator.RequestAsync<GetDeploymentProcessRequest, GetDeploymentProcessResponse>(request, cancellationToken).ConfigureAwait(false);

        return Ok(response);
    }

    // The references are read through the project (its deployment process and its releases' package versions), so they live under it.
    [HttpGet("{projectId:int}/package-references")]
    [CanonicalRoute("GET", "/api/v2/projects/{projectId:int}/package-references")]
    [BindsAsMessage]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetPackageReferencesResponse))]
    public async Task<IActionResult> GetPackageReferencesAsync(int projectId, [FromQuery] int? channelId = null)
    {
        var request = new GetPackageReferencesRequest { ProjectId = projectId, ChannelId = channelId };
        var response = await _mediator.RequestAsync<GetPackageReferencesRequest, GetPackageReferencesResponse>(request).ConfigureAwait(false);

        return Ok(response);
    }
}
