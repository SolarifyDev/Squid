using Microsoft.Net.Http.Headers;

namespace Squid.Api.OpenApi;

/// <summary>
/// Writes a cached OpenAPI document: always with its <c>ETag</c> and <c>Cache-Control: private, no-cache</c> (the document is for the signed-in
/// caller only, and changes when the server is upgraded), and as a bodiless 304 when <c>If-None-Match</c> already names that tag.
/// </summary>
public static class OpenApiDocumentResponse
{
    public const string CacheControl = "private, no-cache";

    public static Task WriteAsync(HttpContext context, OpenApiDocumentPayload payload)
    {
        context.Response.Headers.ETag = payload.ETag;
        context.Response.Headers.CacheControl = CacheControl;

        if (IsNotModified(context.Request, payload)) return NotModified(context.Response);

        context.Response.ContentType = "application/json";
        context.Response.ContentLength = payload.Json.Length;

        return context.Response.Body.WriteAsync(payload.Json, context.RequestAborted).AsTask();
    }

    public static bool IsNotModified(HttpRequest request, OpenApiDocumentPayload payload)
    {
        var current = EntityTagHeaderValue.Parse(payload.ETag);

        return request.GetTypedHeaders().IfNoneMatch.Any(tag => tag.Equals(EntityTagHeaderValue.Any) || tag.Compare(current, useStrongComparison: false));
    }

    private static Task NotModified(HttpResponse response)
    {
        response.StatusCode = StatusCodes.Status304NotModified;

        return Task.CompletedTask;
    }
}
