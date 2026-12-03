using Microsoft.AspNetCore.Authorization;
using Squid.Api.Routing;
using Squid.Message.Models.Server;
using Squid.Message.Requests.Server;

namespace Squid.Api.Controllers;

[Authorize]
[ApiController]
[Route("api/server-configuration")]
[CanonicalRoutes("2026-12-02", Resource = "server-settings")]
public class ServerConfigurationController : ControllerBase
{
    private readonly IMediator _mediator;

    public ServerConfigurationController(IMediator mediator)
    {
        _mediator = mediator;
    }

    // Answers the bare configuration object, not an envelope, exactly as it always has.
    [HttpGet]
    [SucceededBy(nameof(GetServerConfigurationAsync))]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(ServerConfigurationResponse))]
    public async Task<IActionResult> Get(CancellationToken cancellationToken)
    {
        var response = await _mediator.RequestAsync<GetServerConfigurationRequest, GetServerConfigurationResponse>(new GetServerConfigurationRequest(), cancellationToken).ConfigureAwait(false);

        return Ok(ToLegacyResponse(response.Data));
    }

    [CanonicalRoute("GET", "")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetServerConfigurationResponse))]
    public async Task<IActionResult> GetServerConfigurationAsync(CancellationToken cancellationToken)
    {
        var response = await _mediator.RequestAsync<GetServerConfigurationRequest, GetServerConfigurationResponse>(new GetServerConfigurationRequest(), cancellationToken).ConfigureAwait(false);

        return Ok(response);
    }

    [CanonicalRoute("GET", "certificate-rotation")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetServerCertificateRotationResponse))]
    public async Task<IActionResult> GetServerCertificateRotationAsync(CancellationToken cancellationToken)
    {
        var response = await _mediator.RequestAsync<GetServerCertificateRotationRequest, GetServerCertificateRotationResponse>(new GetServerCertificateRotationRequest(), cancellationToken).ConfigureAwait(false);

        return Ok(response);
    }

    private static ServerConfigurationResponse ToLegacyResponse(ServerConfigurationDto configuration) => new()
    {
        ServerUrl = configuration.ServerUrl,
        CommsUrl = configuration.CommsUrl,
        ServerThumbprint = configuration.ServerThumbprint,
        PollingEnabled = configuration.PollingEnabled,
        PollingPort = configuration.PollingPort
    };
}

public class ServerConfigurationResponse
{
    public string ServerUrl { get; set; }
    public string CommsUrl { get; set; }
    public string ServerThumbprint { get; set; }
    public bool PollingEnabled { get; set; }
    public int PollingPort { get; set; }
}
