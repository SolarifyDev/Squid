using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Net.Http.Headers;

namespace Squid.Api.Filters;

/// <summary>Adds the JWT bearer challenge to any MVC 401 result that did not already provide one.</summary>
public sealed class BearerChallengeResultFilter : IAlwaysRunResultFilter
{
    public void OnResultExecuting(ResultExecutingContext context)
    {
        var response = context.HttpContext.Response;
        var statusCode = context.Result is IStatusCodeActionResult statusResult
            ? statusResult.StatusCode
            : null;

        if ((statusCode ?? response.StatusCode) == StatusCodes.Status401Unauthorized
            && !response.Headers.ContainsKey(HeaderNames.WWWAuthenticate))
        {
            response.Headers[HeaderNames.WWWAuthenticate] = JwtBearerDefaults.AuthenticationScheme;
        }
    }

    public void OnResultExecuted(ResultExecutedContext context)
    {
    }
}
