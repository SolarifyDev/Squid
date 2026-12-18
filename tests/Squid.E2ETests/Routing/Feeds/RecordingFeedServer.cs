using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Squid.E2ETests.Routing.Feeds;

/// <summary>
/// A package feed on a loopback port that records every request it receives (method, path and query, Authorization header). It answers a Helm
/// <c>index.yaml</c> listing one chart, and 404 to anything else (so a NuGet client falls back from its V3 service index to the V2 search URL).
/// </summary>
public sealed class RecordingFeedServer : IDisposable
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

    private readonly ConcurrentQueue<string> _requests = new();
    private HttpListener _listener = new();

    public RecordingFeedServer()
    {
        // Probing for a port and binding it later races other test classes (and the previous instance's TIME_WAIT socket):
        // another listener can take the port between the probe releasing it and HttpListener binding it. Retry with a fresh
        // port until a bind sticks instead of failing the test with "Address already in use".
        for (var attempt = 1; ; attempt++)
        {
            BaseUri = $"http://127.0.0.1:{FreePort()}/";
            _listener = new HttpListener();
            _listener.Prefixes.Add(BaseUri);

            try
            {
                _listener.Start();
                break;
            }
            catch (HttpListenerException) when (attempt < 20)
            {
                _listener.Close();
            }
        }

        _ = Task.Run(ServeAsync);
    }

    public string BaseUri { get; }

    /// <summary>The requests received since the last call, in arrival order, and forgets them.</summary>
    public List<string> TakeRequests()
    {
        var taken = new List<string>();

        while (_requests.TryDequeue(out var request)) taken.Add(request);

        return taken;
    }

    public void Dispose()
    {
        // Close() alone: on Linux a Close() after Stop() binds the port again to release it, and throws if another test took the port meanwhile.
        _listener.Close();
    }

    private async Task ServeAsync()
    {
        while (_listener.IsListening)
        {
            HttpListenerContext context;

            try
            {
                context = await _listener.GetContextAsync().ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException)
            {
                return;
            }

            Answer(context);
        }
    }

    private void Answer(HttpListenerContext context)
    {
        _requests.Enqueue($"{context.Request.HttpMethod} {context.Request.RawUrl} auth={context.Request.Headers["Authorization"]}");

        var found = context.Request.Url!.AbsolutePath.EndsWith("/index.yaml", StringComparison.Ordinal);
        var body = Encoding.UTF8.GetBytes(found ? IndexYaml : "not found");

        context.Response.StatusCode = found ? 200 : 404;
        context.Response.OutputStream.Write(body);
        context.Response.Close();
    }

    private static int FreePort()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);

        probe.Start();

        var port = ((IPEndPoint)probe.LocalEndpoint).Port;

        probe.Stop();

        return port;
    }
}
