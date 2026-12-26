using System.IO.Compression;
using Microsoft.AspNetCore.ResponseCompression;

namespace Squid.Api.Extensions;

/// <summary>
/// Compresses the API's JSON for callers that accept it. A list repeats its property names on every row, so the web UI's larger reads shrink
/// to less than a tenth.
///
/// <para>Over HTTPS too. The attack that made this opt-in (BREACH) needs a browser that signs in to another site's request by itself; this API
/// only takes credentials from headers. The Hangfire dashboard is HTML and stays uncompressed, as do event streams.</para>
///
/// <para>Not at the default level (<see cref="CompressionLevel.Fastest"/>): there Brotli compresses each buffer the JSON is written in by itself,
/// and a long list comes out three times as large for a millisecond less.</para>
/// </summary>
public static class JsonCompressionExtension
{
    public static IServiceCollection AddJsonCompression(this IServiceCollection services)
    {
        services.Configure<BrotliCompressionProviderOptions>(options => options.Level = CompressionLevel.Optimal);
        services.Configure<GzipCompressionProviderOptions>(options => options.Level = CompressionLevel.Optimal);

        return services.AddResponseCompression(options =>
        {
            options.EnableForHttps = true;
            options.MimeTypes = ["application/json"];
        });
    }
}
