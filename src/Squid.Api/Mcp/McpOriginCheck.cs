using Microsoft.AspNetCore.Cors.Infrastructure;

namespace Squid.Api.Mcp;

/// <summary>
/// DNS-rebinding protection the MCP transport requires: a request with an <c>Origin</c> header the API's CORS policy does not allow is refused
/// with 403 before any MCP handling, so a web page cannot drive a local Squid through a user's browser. A request without <c>Origin</c> (every
/// CLI harness) passes. The policy is the existing default CORS policy, not a second list.
/// </summary>
public static class McpOriginCheck
{
    public static void Require(EndpointBuilder endpoint)
    {
        var next = endpoint.RequestDelegate;

        endpoint.RequestDelegate = context => CheckAsync(context, next);
    }

    public static async Task<bool> IsAllowedAsync(HttpContext context)
    {
        var origin = context.Request.Headers.Origin.ToString();

        if (string.IsNullOrEmpty(origin)) return true;

        var policy = await context.RequestServices.GetRequiredService<ICorsPolicyProvider>().GetPolicyAsync(context, null).ConfigureAwait(false);

        return policy != null && policy.IsOriginAllowed(origin);
    }

    private static async Task CheckAsync(HttpContext context, RequestDelegate next)
    {
        if (await IsAllowedAsync(context).ConfigureAwait(false))
        {
            await next(context).ConfigureAwait(false);
            return;
        }

        Log.Warning("Refused an MCP request from origin {Origin}", context.Request.Headers.Origin.ToString());

        context.Response.StatusCode = StatusCodes.Status403Forbidden;
    }
}
