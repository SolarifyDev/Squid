using System.IO;
using System.Linq;
using System.Net.Http;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Squid.Api.Extensions;

namespace Squid.UnitTests.Setup;

/// <summary>
/// The API's JSON over real Kestrel. A long list leaves the server in many buffers, and at the framework's default level Brotli compresses each of
/// them by itself, so the rows it has already seen do not help and the answer is three times as large as it has to be.
/// </summary>
public sealed class JsonCompressionTests : IAsyncLifetime
{
    private static readonly object[] Rows = Enumerable.Range(1, 2000).Select(id => (object)new { DeploymentId = id, ProjectId = id % 460, ChannelName = "Default", ReleaseVersion = $"1.{id % 7}.{id % 40}", State = "Success", CompletedTime = DateTimeOffset.UnixEpoch.AddMinutes(id * 37), HasWarningsOrErrors = false }).ToArray();

    private WebApplication _app;
    private HttpClient _client;

    public async Task InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddJsonCompression();

        _app = builder.Build();
        _app.UseResponseCompression();
        _app.MapGet("/rows", () => Results.Json(Rows));

        await _app.StartAsync();

        _client = new HttpClient { BaseAddress = new Uri(_app.Urls.Single()) };
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _app.DisposeAsync();
    }

    [Theory]
    [InlineData("br")]
    [InlineData("gzip")]
    public async Task LongList_ShrinksToLessThanATenth(string encoding)
    {
        var plain = await GetAsync(null);
        var sent = await GetAsync(encoding);

        sent.Encoding.ShouldBe(encoding);
        sent.Length.ShouldBeLessThan(plain.Length / 10, $"{plain.Length} bytes of JSON were sent as {sent.Length}");
    }

    private async Task<(string Encoding, long Length)> GetAsync(string accepted)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/rows");

        if (accepted != null) request.Headers.TryAddWithoutValidation("Accept-Encoding", accepted);

        using var response = await _client.SendAsync(request);

        return (response.Content.Headers.ContentEncoding.SingleOrDefault(), (await response.Content.ReadAsByteArrayAsync()).Length);
    }
}
