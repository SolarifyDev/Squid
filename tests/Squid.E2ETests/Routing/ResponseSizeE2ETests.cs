using System.IO.Compression;
using System.Net;
using System.Net.Http;
using Shouldly;
using Squid.E2ETests.Infrastructure;
using Xunit;

namespace Squid.E2ETests.Routing;

/// <summary>
/// High fidelity: the real API host on real Kestrel over an isolated Postgres database and Redis, called the way a browser calls it. The web UI's
/// reads are JSON lists that shrink to a fraction, and a UI served from another origin asks for permission before each of them, so both the size
/// of an answer and how long that permission lasts are part of how fast a page opens.
/// </summary>
[Trait("Category", "E2E")]
public class ResponseSizeE2ETests : IClassFixture<KestrelApiHostE2EFixture<ResponseSizeE2ETests>>
{
    private readonly KestrelApiHostE2EFixture<ResponseSizeE2ETests> _fixture;

    public ResponseSizeE2ETests(KestrelApiHostE2EFixture<ResponseSizeE2ETests> fixture)
    {
        _fixture = fixture;
    }

    [Theory]
    [InlineData("gzip, deflate, br", "br")]
    [InlineData("gzip, deflate", "gzip")]
    [InlineData(null, null)]
    public async Task Json_IsCompressedForACallerThatAcceptsIt(string accepted, string expectedEncoding)
    {
        using var plain = await SendAsync(HttpMethod.Get, "/api/v2/permissions?take=100");
        using var response = await SendAsync(HttpMethod.Get, "/api/v2/permissions?take=100", ("Accept-Encoding", accepted));

        var expected = await plain.Content.ReadAsByteArrayAsync();
        var sent = await response.Content.ReadAsByteArrayAsync();

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.MediaType.ShouldBe("application/json");
        response.Content.Headers.ContentEncoding.SingleOrDefault().ShouldBe(expectedEncoding);
        Expand(sent, expectedEncoding).ShouldBe(expected);

        if (expectedEncoding != null) sent.Length.ShouldBeLessThan(expected.Length / 5, $"{expected.Length} bytes of JSON were sent as {sent.Length}");
    }

    [Fact]
    public async Task Preflight_IsRememberedByTheBrowserForTwoHours()
    {
        using var response = await SendAsync(HttpMethod.Options, "/api/v2/projects", ("Origin", KestrelApiHostE2EFixture<ResponseSizeE2ETests>.AllowedOrigin), ("Access-Control-Request-Method", "GET"), ("Access-Control-Request-Headers", "authorization,x-space-id"));

        response.StatusCode.ShouldBe(HttpStatusCode.NoContent);
        response.Headers.GetValues("Access-Control-Max-Age").Single().ShouldBe("7200");
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, params (string Name, string Value)[] headers)
    {
        using var request = new HttpRequestMessage(method, path);

        if (method == HttpMethod.Get) request.Headers.Add("Authorization", $"Bearer {_fixture.Credentials.Jwt}");

        foreach (var (name, value) in headers)
            if (value != null) request.Headers.TryAddWithoutValidation(name, value);

        return await _fixture.Client.SendAsync(request);
    }

    private static byte[] Expand(byte[] sent, string encoding)
    {
        using var source = new MemoryStream(sent);
        using Stream reader = encoding switch { "br" => new BrotliStream(source, CompressionMode.Decompress), "gzip" => new GZipStream(source, CompressionMode.Decompress), _ => source };
        using var expanded = new MemoryStream();

        reader.CopyTo(expanded);

        return expanded.ToArray();
    }
}
