using Squid.Api.Routing;
using Squid.Message.Commands.PackageVersioning;
using Squid.Message.Requests.PackageVersioning;

namespace Squid.Api.Controllers;

/// <summary>How the version of a pushed package is worked out, per package of a feed. A rule belongs to its feed, so its canonical routes sit under the feed.</summary>
[ApiController]
[Route("api/package-version-rules")]
[CanonicalRoutes("2026-12-02")]
public class PackageVersionRuleController(IMediator mediator) : ControllerBase
{
    private const string FeedRules = "/api/v2/external-feeds/{feedId:int}/package-version-rules";

    [HttpGet]
    [CanonicalRoute("GET", FeedRules + "/{packageId}")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetPackageVersionRuleResponse))]
    public async Task<IActionResult> GetPackageVersionRuleAsync([FromQuery] GetPackageVersionRuleRequest request)
    {
        var response = await mediator.RequestAsync<GetPackageVersionRuleRequest, GetPackageVersionRuleResponse>(request).ConfigureAwait(false);

        return Ok(response);
    }

    [HttpGet("list")]
    [SucceededBy(nameof(ListPackageVersionRulePageAsync))]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(ListPackageVersionRulesResponse))]
    public async Task<IActionResult> ListPackageVersionRulesAsync([FromQuery] ListPackageVersionRulesRequest request)
    {
        var response = await mediator.RequestAsync<ListPackageVersionRulesRequest, ListPackageVersionRulesResponse>(request).ConfigureAwait(false);

        return Ok(response);
    }

    [CanonicalRoute("GET", FeedRules)]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(PackageVersionRuleListResponse))]
    public async Task<IActionResult> ListPackageVersionRulePageAsync([FromQuery] PackageVersionRuleListRequest request)
    {
        var response = await mediator.RequestAsync<PackageVersionRuleListRequest, PackageVersionRuleListResponse>(request).ConfigureAwait(false);

        return Ok(response);
    }

    [HttpPost("set")]
    [CanonicalRoute("POST", FeedRules)]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(SetPackageVersionRuleResponse))]
    public async Task<IActionResult> SetPackageVersionRuleAsync([FromBody] SetPackageVersionRuleCommand command)
    {
        var response = await mediator.SendAsync<SetPackageVersionRuleCommand, SetPackageVersionRuleResponse>(command).ConfigureAwait(false);

        return Ok(response);
    }
}
