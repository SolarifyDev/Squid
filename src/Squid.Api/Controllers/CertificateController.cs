using Squid.Api.Routing;
using Squid.Message.Commands.Deployments.Certificate;
using Squid.Message.Requests.Deployments.Certificate;

namespace Squid.Api.Controllers;

[ApiController]
[Route("api/certificates")]
[CanonicalRoutes("2026-12-01")]
public class CertificateController : ControllerBase
{
    private readonly IMediator _mediator;

    public CertificateController(IMediator mediator)
    {
        _mediator = mediator;
    }

    [HttpPost("create")]
    [CanonicalRoute("POST", "", CreatedAt = nameof(GetCertificateAsync))]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(CreateCertificateResponse))]
    public async Task<IActionResult> CreateCertificateAsync([FromBody] CreateCertificateCommand command)
    {
        var response = await _mediator.SendAsync<CreateCertificateCommand, CreateCertificateResponse>(command).ConfigureAwait(false);

        return Ok(response);
    }

    [HttpPost("update")]
    [CanonicalRoute("PUT", "{id:int}")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(UpdateCertificateResponse))]
    public async Task<IActionResult> UpdateCertificateAsync([FromBody] UpdateCertificateCommand command)
    {
        var response = await _mediator.SendAsync<UpdateCertificateCommand, UpdateCertificateResponse>(command).ConfigureAwait(false);

        return Ok(response);
    }

    [HttpPost("replace")]
    [CanonicalRoute("PUT", "{id:int}/replacement")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(ReplaceCertificateResponse))]
    public async Task<IActionResult> ReplaceCertificateAsync([FromBody] ReplaceCertificateCommand command)
    {
        var response = await _mediator.SendAsync<ReplaceCertificateCommand, ReplaceCertificateResponse>(command).ConfigureAwait(false);

        return Ok(response);
    }

    [HttpPost("delete")]
    [CanonicalRoute("DELETE", "{id:int}")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(DeleteCertificatesResponse))]
    public async Task<IActionResult> DeleteCertificatesAsync([FromBody] DeleteCertificatesCommand command)
    {
        var response = await _mediator.SendAsync<DeleteCertificatesCommand, DeleteCertificatesResponse>(command).ConfigureAwait(false);

        return Ok(response);
    }

    [HttpGet("list")]
    [SucceededBy(nameof(ListCertificatesAsync))]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetCertificatesResponse))]
    public async Task<IActionResult> GetCertificatesAsync([FromQuery] GetCertificatesRequest request)
    {
        var response = await _mediator.RequestAsync<GetCertificatesRequest, GetCertificatesResponse>(request).ConfigureAwait(false);

        return Ok(response);
    }

    [CanonicalRoute("GET", "")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(ListCertificatesResponse))]
    public async Task<IActionResult> ListCertificatesAsync([FromQuery] ListCertificatesRequest request)
    {
        var response = await _mediator.RequestAsync<ListCertificatesRequest, ListCertificatesResponse>(request).ConfigureAwait(false);

        return Ok(response);
    }

    [CanonicalRoute("GET", "{id:int}")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetCertificateResponse))]
    public async Task<IActionResult> GetCertificateAsync([FromQuery] GetCertificateRequest request)
    {
        var response = await _mediator.RequestAsync<GetCertificateRequest, GetCertificateResponse>(request).ConfigureAwait(false);

        return Ok(response);
    }
}
