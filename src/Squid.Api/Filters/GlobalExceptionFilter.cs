using System.Net;
using Microsoft.AspNetCore.Mvc.Filters;
using Serilog;
using Squid.Api.Errors;
using Squid.Api.Routing;
using Squid.Core.Middlewares.DryRun;

namespace Squid.Api.Filters;

public class GlobalExceptionFilter : IExceptionFilter
{
    public void OnException(ExceptionContext context)
    {
        LogException(context);

        var response = SquidErrorResponses.From(context.Exception);

        response.Code = StatusForRoute(context, response.Code);

        WriteRetryAfter(context);

        context.Result = new OkObjectResult(response);
        context.ExceptionHandled = true;
    }

    // Canonical routes answer marked not-found / conflict exceptions with 404 / 409; legacy routes keep the shared mapping.
    private static HttpStatusCode StatusForRoute(ExceptionContext context, HttpStatusCode mapped) => ConflictRule.ForException(context.HttpContext, context.Exception, NotFoundRule.ForException(context.HttpContext, context.Exception, mapped));

    private static void WriteRetryAfter(ExceptionContext context)
    {
        var seconds = SquidErrorResponses.RetryAfterSeconds(context.Exception);

        if (seconds == null) return;

        context.HttpContext.Response.Headers.RetryAfter = seconds.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    // A dry run is stopped and caught by whoever sent it; one that gets here is a bug (500), but not a failure of the request to log as an error.
    private static void LogException(ExceptionContext context)
    {
        if (context.Exception is DryRunHaltException)
        {
            Log.Warning("A dry run reached the exception filter on {Method} {Path}: {Message}", context.HttpContext.Request.Method, context.HttpContext.Request.Path, context.Exception.Message);
            return;
        }

        Log.Error(context.Exception, "Unhandled exception on {Method} {Path}", context.HttpContext.Request.Method, context.HttpContext.Request.Path);
    }
}
