using Microsoft.AspNetCore.Authorization;
using Squid.Api.Routing;
using Squid.Message.Commands.Apps;

namespace Squid.Api.Controllers;

/// <summary>Published apps for people who do not know environments, targets or roles, <c>api/v2/apps</c> (canonical only). Every app is an ordinary project underneath.</summary>
[ApiController]
[Authorize]
[Route("api/apps")]
[CanonicalRoutes("2026-12-22")]
public class AppController(IMediator mediator) : ControllerBase
{
    /// <summary>Publishes a package version as a new app on one server, or as a new version of an app on the server it runs on. It returns once the deployment is queued.</summary>
    [CanonicalRoute("POST", "publish")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(PublishAppResponse))]
    public async Task<IActionResult> PublishAppAsync([FromBody] PublishAppCommand command, CancellationToken ct)
    {
        var response = await mediator.SendAsync<PublishAppCommand, PublishAppResponse>(command, ct).ConfigureAwait(false);

        return Ok(response);
    }
}
