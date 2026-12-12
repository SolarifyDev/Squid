using System.Collections.Concurrent;
using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Logging;

namespace Squid.E2ETests.Routing.Feeds;

/// <summary>
/// A package feed on a loopback port that records every request it receives (method, path and query, Authorization header). It answers a Helm
/// <c>index.yaml</c> listing one chart, and 404 to anything else (so a NuGet client falls back from its V3 service index to the V2 search URL).
/// </summary>
public sealed class RecordingFeedServer : IAsyncDisposable
{
    public const string Chart = "acme-web";

    private const string IndexYaml = $"""
        apiVersion: v1
        entries:
          {Chart}:
            - version: 1.2.0
              description: the second release
              created: "2026-01-02T00:00:00Z"
            - version: 1.1.0
              description: the first release
              created: "2026-01-01T00:00:00Z"
        """;

    private readonly WebApplication _app;
    private readonly ConcurrentQueue<string> _requests = new();

    private RecordingFeedServer(WebApplication app)
    {
        _app = app;
        _app.Run(AnswerAsync);
    }

    public static async Task<RecordingFeedServer> StartAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
        var server = new RecordingFeedServer(builder.Build());

        try
        {
            await server._app.StartAsync();
            return server;
        }
        catch
        {
            await server._app.DisposeAsync();
            throw;
        }
    }

    public string BaseUri => _app.Urls.Single().TrimEnd('/') + "/";

    /// <summary>The requests received since the last call, in arrival order, and forgets them.</summary>
    public List<string> TakeRequests()
    {
        var taken = new List<string>();

        while (_requests.TryDequeue(out var request)) taken.Add(request);

        return taken;
    }

    public async ValueTask DisposeAsync()
    {
        await using var app = _app;
        await app.StopAsync();
    }

    private Task AnswerAsync(HttpContext context)
    {
        var target = context.Features.Get<IHttpRequestFeature>()!.RawTarget;
        _requests.Enqueue($"{context.Request.Method} {target} auth={context.Request.Headers.Authorization}");
        var found = context.Request.Path.Value?.EndsWith("/index.yaml", StringComparison.Ordinal) == true;
        context.Response.StatusCode = found ? 200 : 404;
        return context.Response.WriteAsync(found ? IndexYaml : "not found");
    }
}
