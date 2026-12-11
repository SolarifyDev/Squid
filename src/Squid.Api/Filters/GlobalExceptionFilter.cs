using System.Net;
using Microsoft.AspNetCore.Mvc.Filters;
using Serilog;
using Squid.Api.Errors;
using Squid.Api.Routing;
using Squid.Core.Middlewares.DryRun;
using Squid.Core.Middlewares.SpaceScope;

namespace Squid.Api.Filters;

public class GlobalExceptionFilter : IExceptionFilter
{
    /// <summary>The status recorded for a request its client closed before the answer (nginx's 499); the client never sees it.</summary>
    public const int ClientClosedRequestStatus = 499;

    public void OnException(ExceptionContext context)
    {
        if (IsClosedByClient(context))
        {
            EndClosedRequest(context);
            return;
        }

        LogException(context);

        var response = SquidErrorResponses.From(context.Exception);

        response.Code = StatusForRoute(context, response.Code);

        WriteRetryAfter(context);

        context.Result = new OkObjectResult(response);
        context.ExceptionHandled = true;
    }

    // The client went away (a long poll it stopped waiting for, a page it left) and the request's token cancelled the work: nothing failed on the server
    // and nobody reads an answer. A cancellation the client did not cause (a timeout, a shutdown) still goes the error path.
    private static bool IsClosedByClient(ExceptionContext context) => context.Exception is OperationCanceledException && context.HttpContext.RequestAborted.IsCancellationRequested;

    private static void EndClosedRequest(ExceptionContext context)
    {
        Log.Information("{Method} {Path} ended: the client closed the request", context.HttpContext.Request.Method, context.HttpContext.Request.Path);

        if (!context.HttpContext.Response.HasStarted) context.HttpContext.Response.StatusCode = ClientClosedRequestStatus;
        context.Result = new EmptyResult();
        context.ExceptionHandled = true;
    }

    // Canonical routes answer cross-space denials with 403 and marked not-found / conflict exceptions with 404 / 409; legacy routes keep the
    // shared mapping so their pinned responses stay byte-for-byte what main answered.
    private static HttpStatusCode StatusForRoute(ExceptionContext context, HttpStatusCode mapped)
    {
        if (context.Exception is CrossSpaceAccessDeniedException && IsCanonical(context)) mapped = HttpStatusCode.Forbidden;

        return ConflictRule.ForException(context.HttpContext, context.Exception, NotFoundRule.ForException(context.HttpContext, context.Exception, mapped));
    }

    private static bool IsCanonical(ExceptionContext context) =>
        context.HttpContext.GetEndpoint()?.Metadata.GetMetadata<CanonicalRouteMetadata>() != null;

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
