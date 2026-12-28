using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Squid.Core.Services.Assistant.Models;
using Squid.Core.Services.Assistant.Models.Exceptions;
using Squid.Core.Services.Http;
using Squid.Message.Models.Assistant;

namespace Squid.IntegrationTests.Services.Assistant;

/// <summary>
/// Integration tier, real sockets (no mocks): the connection to the model as the production handler builds it, with short timings injected. A local server stays silent for longer than every timing the handler has and
/// then answers; one drops the connection; one redirects and records what reaches the host it redirects to; one never answers HTTP/2 pings; a proxy carries the request; and the options the handler sets on its sockets are read back.
/// </summary>
public class ModelHttpSocketIntegrationTests
{
    private const string Key = "test-key-not-real-7e41";

    // Connecting may take as long as in the product: a busy machine can need seconds for it, and no test here is about that limit.
    private static readonly ModelHttpTimings Short = new(ModelHttpTimings.Default.ConnectTimeout, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1), 2);

    // Every timing but the pooled connection's lifetime is two seconds or less: a server silent for three seconds is silent for longer than all of them, the one for connecting included.
    private static readonly ModelHttpTimings ShorterThanSilence = Short with { ConnectTimeout = TimeSpan.FromSeconds(2) };

    private static readonly TimeSpan Silence = TimeSpan.FromSeconds(3);

    private const string SseHead = "HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nTransfer-Encoding: chunked\r\n\r\n";

    [Fact]
    public async Task AServerSilentLongerThanEveryTiming_BeforeItAnswers_IsNotCutOff()
    {
        await using var server = TestServer.Start(async (stream, _) =>
        {
            await ReadRequestAsync(stream);
            await Task.Delay(Silence);
            await WriteAsync(stream, SseHead + Chunk("data: late\n\n") + "0\r\n\r\n");
        });

        var clock = Stopwatch.StartNew();
        var events = await PostAsync(server.Url, ShorterThanSilence);

        events.Select(e => e.Data).ShouldBe(["late"]);
        clock.Elapsed.ShouldBeGreaterThan(Silence - TimeSpan.FromMilliseconds(200));
    }

    [Fact]
    public async Task AServerSilentInTheMiddleOfTheAnswer_IsNotCutOff_Either()
    {
        await using var server = TestServer.Start(async (stream, _) =>
        {
            await ReadRequestAsync(stream);
            await WriteAsync(stream, SseHead + Chunk("data: first\n\n"));
            await Task.Delay(Silence);
            await WriteAsync(stream, Chunk("data: second\n\n") + "0\r\n\r\n");
        });

        (await PostAsync(server.Url, ShorterThanSilence)).Select(e => e.Data).ShouldBe(["first", "second"]);
    }

    [Fact]
    public async Task TheClientFromTheFactory_HasNoRequestTimeout_AndTheHandlerHasNoTimeoutButConnecting()
    {
        using var client = new ModelHttpClientFactory(NoHostScope()).Create();
        using var handler = ModelHttpClient.CreateHandler();

        client.Timeout.ShouldBe(Timeout.InfiniteTimeSpan, "HttpClient's own default would cut an answer off after 100 seconds");
        handler.ConnectTimeout.ShouldBe(TimeSpan.FromSeconds(15));
        handler.AllowAutoRedirect.ShouldBeFalse();
        handler.PooledConnectionLifetime.ShouldBe(TimeSpan.FromMinutes(5));
        handler.KeepAlivePingDelay.ShouldBe(TimeSpan.FromSeconds(30));
        handler.KeepAlivePingTimeout.ShouldBe(TimeSpan.FromSeconds(20));
        handler.KeepAlivePingPolicy.ShouldBe(HttpKeepAlivePingPolicy.WithActiveRequests);
        await Task.CompletedTask;
    }

    [Fact]
    public async Task AServerThatDropsTheConnectionInTheMiddleOfTheAnswer_EndsItAsAConnectionLost()
    {
        await using var server = TestServer.Start(async (stream, socket) =>
        {
            await ReadRequestAsync(stream);
            await WriteAsync(stream, SseHead + Chunk("data: partial\n\n"));
            await Task.Delay(200);
            socket.LingerState = new LingerOption(true, 0);
            socket.Close();
        });

        var ex = await Should.ThrowAsync<ModelConnectionLostException>(() => PostAsync(server.Url, Short));

        ex.Message.ShouldContain("connection to the model was lost");
    }

    [Fact]
    public async Task AServerThatClosesBeforeAnyAnswer_IsUnreachable()
    {
        await using var server = TestServer.Start(async (stream, socket) =>
        {
            await ReadRequestAsync(stream);
            socket.LingerState = new LingerOption(true, 0);
            socket.Close();
        });

        await Should.ThrowAsync<ModelUnreachableException>(() => PostAsync(server.Url, Short));
    }

    [Fact]
    public async Task ARedirect_IsAClearModelError_AndNothingReachesTheHostItPointsTo()
    {
        var secondRequests = new List<string>();

        await using var second = TestServer.Start(async (stream, _) => secondRequests.Add(await ReadRequestAsync(stream)));
        await using var first = TestServer.Start(async (stream, _) =>
        {
            await ReadRequestAsync(stream);
            await WriteAsync(stream, $"HTTP/1.1 307 Temporary Redirect\r\nLocation: {second.Url}/stolen\r\nContent-Length: 0\r\n\r\n");
        });

        var ex = await Should.ThrowAsync<ModelRedirectedException>(() => PostAsync(first.Url, Short, new Dictionary<string, string> { ["x-api-key"] = Key }));

        ex.StatusCode.ShouldBe(307);
        ex.Message.ShouldContain("does not follow redirects");
        ex.Message.ShouldNotContain(second.Url, customMessage: "where it pointed is not repeated");
        await Task.Delay(300);
        secondRequests.ShouldBeEmpty("no request, so neither the API key nor the conversation, reached the second host");
        second.Connections.ShouldBe(0);
    }

    [Theory]
    [InlineData(301)]
    [InlineData(302)]
    [InlineData(303)]
    [InlineData(307)]
    [InlineData(308)]
    public async Task EveryRedirectStatus_IsRefused(int status)
    {
        await using var server = TestServer.Start(async (stream, _) =>
        {
            await ReadRequestAsync(stream);
            await WriteAsync(stream, $"HTTP/1.1 {status} Redirect\r\nLocation: http://127.0.0.1:1/x\r\nContent-Length: 0\r\n\r\n");
        });

        (await Should.ThrowAsync<ModelRedirectedException>(() => PostAsync(server.Url, Short))).StatusCode.ShouldBe(status);
    }

    [Fact]
    public async Task AnHttp2PeerThatNeverAnswersPings_IsFoundDead_WhileARequestIsInFlight()
    {
        using var certificate = TestServer.NewCertificate();
        var pings = 0;

        await using var server = TestServer.StartHttp2(certificate, () => Interlocked.Increment(ref pings));

        var clock = Stopwatch.StartNew();
        var ex = await Should.ThrowAsync<ModelCallException>(() => PostAsync(server.Url.Replace("http://", "https://"), Short, trustAnyCertificate: true));

        (ex is ModelUnreachableException or ModelConnectionLostException).ShouldBeTrue($"was {ex.GetType().Name}");
        pings.ShouldBeGreaterThan(0, "the requests go out as HTTP/2 (version 2.0, or lower when the server cannot), the only protocol with pings");
        clock.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(10), "ping delay 1s + ping timeout 1s, not a minute of silence");
    }

    [Fact]
    public async Task ARequestThroughAProxy_StillWorks_TheConnectCallbackConnectsToTheProxy()
    {
        string requestLine = null;

        await using var proxy = TestServer.Start(async (stream, _) =>
        {
            requestLine = (await ReadRequestAsync(stream)).Split("\r\n")[0];
            await WriteAsync(stream, SseHead + Chunk("data: via proxy\n\n") + "0\r\n\r\n");
        });

        var events = await PostAsync("http://model.invalid/v1/chat", Short, proxy: new WebProxy(proxy.Url));

        events.Select(e => e.Data).ShouldBe(["via proxy"]);
        requestLine.ShouldBe("POST http://model.invalid/v1/chat HTTP/1.1", "the proxy was asked for the model's address: the callback connected to the proxy, not to the host it could not resolve");
    }

    [Fact]
    public async Task AnHttpsRequestThroughAProxy_IsTunnelledWithConnect()
    {
        using var certificate = TestServer.NewCertificate();
        string connectLine = null;

        await using var proxy = TestServer.Start(async (stream, _) =>
        {
            connectLine = (await ReadRequestAsync(stream)).Split("\r\n")[0];
            await WriteAsync(stream, "HTTP/1.1 200 Connection established\r\n\r\n");

            using var tls = new SslStream(stream);

            await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = certificate });
            await ReadRequestAsync(tls);
            await WriteAsync(tls, SseHead + Chunk("data: tunnelled\n\n") + "0\r\n\r\n");
        });

        var events = await PostAsync("https://model.invalid/v1/chat", Short, proxy: new WebProxy(proxy.Url), trustAnyCertificate: true);

        events.Select(e => e.Data).ShouldBe(["tunnelled"]);
        connectLine.ShouldBe("CONNECT model.invalid:443 HTTP/1.1");
    }

    [Fact]
    public async Task TheKeepAliveOptions_AreSetOnEveryConnection_AfterItIsMade()
    {
        await using var server = TestServer.Start(async (stream, _) => await Task.Delay(500));

        await using var stream = await ModelHttpClient.ConnectAsync(new DnsEndPoint("127.0.0.1", server.Port), Short, CancellationToken.None);

        var socket = ((ModelConnectionStream)stream).Connection;

        socket.Connected.ShouldBeTrue("setting the options before connecting made every connection fail on Linux");
        ((int)socket.GetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive)).ShouldNotBe(0);
        ((int)socket.GetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime)).ShouldBe(1);
        ((int)socket.GetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval)).ShouldBe(1);
        ((int)socket.GetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveRetryCount)).ShouldBe(2);
    }

    [Fact]
    public void TheDefaultTimings_AreTheOnesTheOwnerSet()
    {
        var timings = ModelHttpTimings.Default;

        (timings.ConnectTimeout, timings.PooledConnectionLifetime).ShouldBe((TimeSpan.FromSeconds(15), TimeSpan.FromMinutes(5)));
        (timings.PingDelay, timings.PingTimeout).ShouldBe((TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(20)));
        (timings.KeepAliveIdle, timings.KeepAliveInterval, timings.KeepAliveProbes).ShouldBe((TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(10), 3));
    }

    // ── Helpers ─────────────────────────────────────────────────────────────

    private static ILifetimeScope NoHostScope() => new ContainerBuilder().Build().BeginLifetimeScope();

    private static async Task<List<SseEvent>> PostAsync(string url, ModelHttpTimings timings, Dictionary<string, string> headers = null, IWebProxy proxy = null, bool trustAnyCertificate = false)
    {
        var handler = ModelHttpClient.CreateHandler(timings);

        if (proxy != null) handler.Proxy = proxy;
        else handler.UseProxy = false;

        if (trustAnyCertificate) handler.SslOptions.RemoteCertificateValidationCallback = (_, _, _, _) => true;

        var http = new ModelHttp(new FixedClients(handler));
        var connection = new ModelConnection(url, Key, "m", null);

        // The production code has no timeout, so a regression would hang: the test gives up instead.
        return await ReadAllAsync(http, connection, url, headers ?? new Dictionary<string, string>()).WaitAsync(TimeSpan.FromSeconds(30));
    }

    private static async Task<List<SseEvent>> ReadAllAsync(ModelHttp http, ModelConnection connection, string url, Dictionary<string, string> headers)
    {
        var events = new List<SseEvent>();

        await foreach (var sse in http.PostEventsAsync(connection, url, headers, "{\"a\":1}", CancellationToken.None)) events.Add(sse);

        return events;
    }

    private sealed class FixedClients(SocketsHttpHandler handler) : IModelHttpClientFactory
    {
        public HttpClient Create() => new(handler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };
    }

    private static string Chunk(string text) => $"{Encoding.UTF8.GetByteCount(text):x}\r\n{text}\r\n";

    private static async Task WriteAsync(Stream stream, string text)
    {
        await stream.WriteAsync(Encoding.UTF8.GetBytes(text));
        await stream.FlushAsync();
    }

    // Reads one HTTP/1.1 request: the head, and as much body as Content-Length says.
    private static async Task<string> ReadRequestAsync(Stream stream)
    {
        var head = new StringBuilder();
        var buffer = new byte[1];

        while (!head.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
        {
            if (await stream.ReadAsync(buffer) == 0) break;

            head.Append((char)buffer[0]);
        }

        var length = head.ToString().Split("\r\n").Where(l => l.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)).Select(l => int.Parse(l[15..].Trim())).FirstOrDefault();
        var body = new byte[length];

        for (var read = 0; read < length;) read += await stream.ReadAsync(body.AsMemory(read));

        return head.ToString();
    }

    /// <summary>A loopback server on a port the OS picked, serving each connection with a script.</summary>
    private sealed class TestServer : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly List<Task> _connections = [];
        private int _count;

        private TestServer()
        {
            _listener.Start();
        }

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        public string Url => $"http://127.0.0.1:{Port}";

        public int Connections => _count;

        public static TestServer Start(Func<Stream, Socket, Task> serve)
        {
            var server = new TestServer();

            _ = server.AcceptAsync(async (socket) =>
            {
                await using var stream = new NetworkStream(socket, ownsSocket: false);

                await serve(stream, socket);
            });

            return server;
        }

        // A server that speaks HTTP/2 over TLS and counts the pings it gets, but never answers one nor the request.
        public static TestServer StartHttp2(X509Certificate2 certificate, Action onPing)
        {
            var server = new TestServer();

            _ = server.AcceptAsync(async (socket) =>
            {
                await using var tcp = new NetworkStream(socket, ownsSocket: false);
                await using var tls = new SslStream(tcp);

                await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = certificate, ApplicationProtocols = [SslApplicationProtocol.Http2] });
                await ServeHttp2Async(tls, onPing);
            });

            return server;
        }

        private async Task AcceptAsync(Func<Socket, Task> serve)
        {
            try
            {
                while (!_stop.IsCancellationRequested)
                {
                    var socket = await _listener.AcceptSocketAsync(_stop.Token);

                    Interlocked.Increment(ref _count);
                    lock (_connections) _connections.Add(Task.Run(async () =>
                    {
                        try
                        {
                            await serve(socket);
                        }
                        catch (Exception)
                        {
                            // A client that went away is the point of some tests.
                        }
                        finally
                        {
                            socket.Dispose();
                        }
                    }));
                }
            }
            catch (OperationCanceledException)
            {
            }
        }

        // The client preface, its settings (acknowledged), then frames until the client gives up; a PING (type 6) is counted and not answered.
        private static async Task ServeHttp2Async(Stream stream, Action onPing)
        {
            var preface = new byte[24];

            await stream.ReadExactlyAsync(preface);
            await stream.WriteAsync(new byte[] { 0, 0, 0, 4, 0, 0, 0, 0, 0 });
            await stream.FlushAsync();

            var header = new byte[9];

            while (true)
            {
                await stream.ReadExactlyAsync(header);

                var length = (header[0] << 16) | (header[1] << 8) | header[2];
                var payload = new byte[length];

                await stream.ReadExactlyAsync(payload);

                if (header[3] == 4 && (header[4] & 1) == 0)
                {
                    await stream.WriteAsync(new byte[] { 0, 0, 0, 4, 1, 0, 0, 0, 0 });
                    await stream.FlushAsync();
                }

                if (header[3] == 6) onPing();
            }
        }

        public static X509Certificate2 NewCertificate()
        {
            using var key = RSA.Create(2048);
            var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            using var created = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));

            return new X509Certificate2(created.Export(X509ContentType.Pfx), (string)null, X509KeyStorageFlags.Exportable);
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            _listener.Stop();

            Task[] running;

            lock (_connections) running = _connections.ToArray();

            await Task.WhenAny(Task.WhenAll(running), Task.Delay(TimeSpan.FromSeconds(2)));
            _stop.Dispose();
        }
    }
}
