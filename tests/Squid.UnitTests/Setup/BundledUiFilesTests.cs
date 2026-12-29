using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Squid.Api.Extensions;

namespace Squid.UnitTests.Setup;

/// <summary>
/// The bundled UI's files over real Kestrel: a script or stylesheet goes out as the smallest copy the browser accepts, a file whose name holds a
/// hash of its content is kept by the browser for good, and <c>index.html</c>, which names those files, is checked on every visit.
/// </summary>
public sealed class BundledUiFilesTests : IAsyncLifetime
{
    private const string ForGood = "public, max-age=31536000, immutable";
    private const string EveryVisit = "no-cache";

    private readonly string _contentRoot = Path.Combine(Path.GetTempPath(), $"squid-ui-files-{Guid.NewGuid():N}");
    private WebApplication _app;
    private HttpClient _client;

    public async Task InitializeAsync()
    {
        WriteFile("index.html", "the page");
        WriteFile("favicon.png", "the icon");
        WriteFile("assets/app-1a2b.js", "the script");
        WriteFile("assets/app-1a2b.js.br", "the script, brotli");
        WriteFile("assets/app-1a2b.js.gz", "the script, gzip");
        WriteFile("assets/app-3c4d.css", "the styles");
        WriteFile("assets/app-3c4d.css.gz", "the styles, gzip");
        WriteFile("assets/geist-5e6f.woff2", "the font");

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = _contentRoot });
        builder.WebHost.UseUrls("http://127.0.0.1:0");

        _app = builder.Build();
        _app.UseBundledSpaFiles(_app.Environment);
        _app.UseRouting();
        _app.MapBundledSpaFallback(_app.Environment);

        await _app.StartAsync();

        _client = new HttpClient { BaseAddress = new Uri(_app.Urls.Single()) };
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _app.DisposeAsync();
        Directory.Delete(_contentRoot, true);
    }

    [Theory]
    [InlineData("/assets/app-1a2b.js", "gzip, deflate, br, zstd", "br", "the script, brotli", "text/javascript")]
    [InlineData("/assets/app-1a2b.js", "gzip, deflate", "gzip", "the script, gzip", "text/javascript")]
    [InlineData("/assets/app-1a2b.js", "br;q=0, gzip", "gzip", "the script, gzip", "text/javascript")]
    [InlineData("/assets/app-1a2b.js", null, null, "the script", "text/javascript")]
    [InlineData("/assets/app-3c4d.css", "gzip, br", "gzip", "the styles, gzip", "text/css")]
    [InlineData("/assets/geist-5e6f.woff2", "gzip, br", null, "the font", "font/woff2")]
    public async Task HashedFile_GoesOutAsTheSmallestCopyTheBrowserAccepts_AndIsKeptForGood(string path, string accepted, string expectedEncoding, string expectedBody, string expectedType)
    {
        using var response = await GetAsync(path, "Accept-Encoding", accepted);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync()).ShouldBe(expectedBody);
        response.Content.Headers.ContentEncoding.SingleOrDefault().ShouldBe(expectedEncoding);
        response.Content.Headers.ContentType!.MediaType.ShouldBe(expectedType);
        response.Headers.GetValues("Cache-Control").Single().ShouldBe(ForGood);
        response.Headers.Vary.ShouldBe(["Accept-Encoding"]);
    }

    [Theory]
    [InlineData("/", "the page")]
    [InlineData("/index.html", "the page")]
    [InlineData("/Spaces-1/projects/orders-api", "the page")]
    [InlineData("/favicon.png", "the icon")]
    public async Task AnyOtherFile_IsCheckedOnEveryVisit_AndNotSentAgainWhileItIsTheSame(string path, string expectedBody)
    {
        using var first = await GetAsync(path);
        using var second = await GetAsync(path, "If-None-Match", first.Headers.ETag!.ToString());

        (await first.Content.ReadAsStringAsync()).ShouldBe(expectedBody);
        first.Headers.GetValues("Cache-Control").Single().ShouldBe(EveryVisit);
        second.StatusCode.ShouldBe(HttpStatusCode.NotModified);
    }

    // The page an open tab was loaded from may name files of the release before. The page itself in their place would be kept, for good, as the script.
    [Fact]
    public async Task HashedFileOfAnotherRelease_IsMissing_AndNotAnsweredWithThePage()
    {
        using var response = await GetAsync("/assets/app-0000.js", "Accept-Encoding", "br");

        response.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        response.Headers.CacheControl.ShouldBeNull();
        (await response.Content.ReadAsStringAsync()).ShouldBeEmpty();
    }

    private async Task<HttpResponseMessage> GetAsync(string path, string header = null, string value = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);

        if (value != null) request.Headers.TryAddWithoutValidation(header, value);

        return await _client.SendAsync(request);
    }

    private void WriteFile(string path, string content)
    {
        var file = Path.Combine(_contentRoot, "wwwroot", path);

        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, content);
    }
}
