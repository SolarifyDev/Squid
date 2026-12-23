using Microsoft.AspNetCore.StaticFiles;
using Microsoft.Extensions.FileProviders;
using Microsoft.Net.Http.Headers;
using Squid.Message.Constants;

namespace Squid.Api.Extensions;

/// <summary>
/// Serves the bundled web UI (<c>wwwroot</c>, present only in the all-in-one image) from the same
/// origin as the API. Client-side routes fall back to <c>index.html</c>; server prefixes (API,
/// auth, system, Hangfire dashboard, Swagger) never do, so an unknown API path still 404s and the
/// Hangfire middleware further down the pipeline is still reached. Without <c>wwwroot</c> nothing
/// is registered and the API behaves exactly as before.
///
/// <para>The fallback is anonymous on purpose: the API's global FallbackPolicy requires an
/// authenticated user, and a browser navigation (deep link, refresh) carries no bearer token —
/// without this every client route but <c>/</c> answers 401. Only <c>index.html</c> is served.</para>
///
/// <para>The package upload page (<c>/uploads/{ticket}</c>) has its own fallback: a ticket holds dots, and the general one skips a last segment
/// with a dot as a file name.</para>
///
/// <para>The files are sent small and only once. The UI's build leaves a Brotli and a gzip copy next to every script and stylesheet, and names
/// everything in <c>/assets</c> after a hash of its content, so a browser can keep those for good. The rest, <c>index.html</c> above all, is asked
/// for again on every visit and answered with an empty 304 until the next release.</para>
/// </summary>
public static class SpaHostingExtension
{
    public const string FallbackPattern = "{*path:nonfile:regex(^(?!(api|auth|system|hangfire|swagger)(/|$)).*$)}";

    public static readonly string UploadPagePattern = $"{PackageUploadPages.Prefix.TrimStart('/')}{{ticket}}";

    private const string HashedFilesPath = "/assets";

    // Smallest first.
    private static readonly (string Encoding, string Suffix)[] CompressedCopies = [("br", ".br"), ("gzip", ".gz")];

    private static readonly StaticFileOptions FileOptions = new() { ContentTypeProvider = new UncompressedContentTypes(), OnPrepareResponse = SetCaching };

    public static bool HasBundledSpa(this IWebHostEnvironment env) => env.WebRootFileProvider.GetFileInfo("index.html").Exists;

    public static IApplicationBuilder UseBundledSpaFiles(this IApplicationBuilder app, IWebHostEnvironment env)
    {
        if (!env.HasBundledSpa()) return app;

        return app.UseDefaultFiles().Use((context, next) => PreferCompressedCopy(context, next, env.WebRootFileProvider)).UseStaticFiles(FileOptions);
    }

    public static void MapBundledSpaFallback(this IEndpointRouteBuilder endpoints, IWebHostEnvironment env)
    {
        if (!env.HasBundledSpa()) return;

        endpoints.MapFallbackToFile(FallbackPattern, "index.html", FileOptions).AllowAnonymous();
        endpoints.MapFallbackToFile(UploadPagePattern, "index.html", FileOptions).AllowAnonymous();
    }

    private static Task PreferCompressedCopy(HttpContext context, RequestDelegate next, IFileProvider files)
    {
        if (!context.Request.Path.StartsWithSegments(HashedFilesPath)) return next(context);

        var accepted = context.Request.GetTypedHeaders().AcceptEncoding;
        var copy = CompressedCopies.FirstOrDefault(c => accepted.Any(a => a.Value == c.Encoding && a.Quality != 0) && files.GetFileInfo(context.Request.Path + c.Suffix).Exists);

        context.Response.Headers.Vary = HeaderNames.AcceptEncoding;

        if (copy.Suffix == null) return next(context);

        context.Response.Headers.ContentEncoding = copy.Encoding;
        context.Request.Path += copy.Suffix;

        return next(context);
    }

    private static void SetCaching(StaticFileResponseContext file)
    {
        file.Context.Response.Headers.CacheControl = file.Context.Request.Path.StartsWithSegments(HashedFilesPath) ? "public, max-age=31536000, immutable" : "no-cache";
    }

    /// <summary>A compressed copy has the type of the file it is a copy of.</summary>
    private sealed class UncompressedContentTypes : IContentTypeProvider
    {
        private readonly FileExtensionContentTypeProvider _types = new();

        public bool TryGetContentType(string subpath, out string contentType) => _types.TryGetContentType(OriginalName(subpath), out contentType);

        private static string OriginalName(string subpath)
        {
            var suffix = CompressedCopies.FirstOrDefault(c => subpath.EndsWith(c.Suffix, StringComparison.Ordinal)).Suffix;

            return suffix == null ? subpath : subpath[..^suffix.Length];
        }
    }
}
