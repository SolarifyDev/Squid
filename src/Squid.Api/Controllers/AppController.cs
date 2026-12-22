using Microsoft.AspNetCore.Authorization;
using Squid.Api.Routing;
using Squid.Message.Commands.Apps;
using Squid.Message.Requests.Apps;

namespace Squid.Api.Controllers;

/// <summary>Published apps for people who do not know environments, targets or roles, <c>api/v2/apps</c> (canonical only). Every app is an ordinary project underneath.</summary>
[ApiController]
[Authorize]
[Route("api/apps")]
[CanonicalRoutes("2026-12-22")]
public class AppController(IMediator mediator) : ControllerBase
{
    /// <summary>The published apps the caller may see, each with whether it is up, where it answers and what is wrong with it.</summary>
    [CanonicalRoute("GET", "")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetAppsResponse))]
    public async Task<IActionResult> GetAppsAsync([FromQuery] GetAppsRequest request, CancellationToken ct)
    {
        var response = await mediator.RequestAsync<GetAppsRequest, GetAppsResponse>(request, ct).ConfigureAwait(false);

        return Ok(response);
    }

    /// <summary>One app with its versions and settings.</summary>
    [CanonicalRoute("GET", "{projectId:int}")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetAppResponse))]
    public async Task<IActionResult> GetAppAsync([FromRoute] int projectId, CancellationToken ct)
    {
        var response = await mediator.RequestAsync<GetAppRequest, GetAppResponse>(new GetAppRequest { ProjectId = projectId }, ct).ConfigureAwait(false);

        return Ok(response);
    }

    /// <summary>The servers an app can run on; the ones that cannot be chosen now say why.</summary>
    [CanonicalRoute("GET", "servers")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetAppServersResponse))]
    public async Task<IActionResult> GetAppServersAsync([FromQuery] GetAppServersRequest request, CancellationToken ct)
    {
        var response = await mediator.RequestAsync<GetAppServersRequest, GetAppServersResponse>(request, ct).ConfigureAwait(false);

        return Ok(response);
    }

    /// <summary>Publishes a package version as a new app on one server, or as a new version of an app on the server it runs on. It returns once the deployment is queued.</summary>
    [CanonicalRoute("POST", "publish")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(PublishAppResponse))]
    public async Task<IActionResult> PublishAppAsync([FromBody] PublishAppCommand command, CancellationToken ct)
    {
        var response = await mediator.SendAsync<PublishAppCommand, PublishAppResponse>(command, ct).ConfigureAwait(false);

        return Ok(response);
    }
}
