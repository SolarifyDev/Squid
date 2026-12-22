using System.Net;
using System.Net.Http;
using System.Net.Sockets;

namespace Squid.Core.Services.Http;

/// <summary>The timings of the connection to the model. The defaults are what runs use; a test passes short ones.</summary>
/// <param name="ConnectTimeout">The only timeout a request has: how long a new connection may take. There is deliberately none for the answer.</param>
/// <param name="PooledConnectionLifetime">How long a connection is reused before a new one is made (so a changed DNS answer is picked up).</param>
/// <param name="PingDelay">HTTP/2: how long a connection with a request in flight may be silent before a ping is sent.</param>
/// <param name="PingTimeout">HTTP/2: how long a ping may go unanswered before the connection is dropped.</param>
/// <param name="KeepAliveIdle">TCP: how long a connection is silent before the first probe.</param>
/// <param name="KeepAliveInterval">TCP: the time between probes.</param>
/// <param name="KeepAliveProbes">TCP: how many probes go unanswered before the connection is dropped.</param>
public sealed record ModelHttpTimings(TimeSpan ConnectTimeout, TimeSpan PooledConnectionLifetime, TimeSpan PingDelay, TimeSpan PingTimeout, TimeSpan KeepAliveIdle, TimeSpan KeepAliveInterval, int KeepAliveProbes)
{
    public static ModelHttpTimings Default { get; } = new(TimeSpan.FromSeconds(15), TimeSpan.FromMinutes(5), TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(10), 3);
}

/// <summary>
/// The connection to a model: its own named client and handler. It never follows a redirect (one would carry the API key, and on a 307 the whole conversation, to another host) and has no timeout for the
/// answer, which may queue or think for as long as it likes. A dead peer is found instead: HTTP/2 pings while a request is in flight, and TCP keep-alive probes for every connection.
/// </summary>
public static class ModelHttpClient
{
    public const string Name = "assistant-model";

    public static SocketsHttpHandler CreateHandler(ModelHttpTimings timings = null)
    {
        timings ??= ModelHttpTimings.Default;

        return new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            ConnectTimeout = timings.ConnectTimeout,
            PooledConnectionLifetime = timings.PooledConnectionLifetime,
            KeepAlivePingDelay = timings.PingDelay,
            KeepAlivePingTimeout = timings.PingTimeout,
            KeepAlivePingPolicy = HttpKeepAlivePingPolicy.WithActiveRequests,
            ConnectCallback = (context, ct) => ConnectAsync(context.DnsEndPoint, timings, ct)
        };
    }

    /// <summary>
    /// Connects to what the handler asks for (the model's host, or the proxy when one is configured: the handler decides) and then turns on TCP keep-alive. The options are set after
    /// <c>ConnectAsync</c>: set before it, every connection failed on Linux.
    /// </summary>
    public static async ValueTask<Stream> ConnectAsync(DnsEndPoint endPoint, ModelHttpTimings timings, CancellationToken ct)
    {
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };

        try
        {
            await socket.ConnectAsync(endPoint, ct).ConfigureAwait(false);

            ApplyKeepAlive(socket, timings);

            return new ModelConnectionStream(socket);
        }
        catch
        {
            socket.Dispose();

            throw;
        }
    }

    public static void ApplyKeepAlive(Socket socket, ModelHttpTimings timings)
    {
        socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
        socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, (int)Math.Ceiling(timings.KeepAliveIdle.TotalSeconds));
        socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval, (int)Math.Ceiling(timings.KeepAliveInterval.TotalSeconds));
        socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveRetryCount, timings.KeepAliveProbes);
    }
}

/// <summary>The stream of one connection to the model; it exposes its socket so the options set on it can be inspected.</summary>
public sealed class ModelConnectionStream(Socket socket) : NetworkStream(socket, ownsSocket: true)
{
    public Socket Connection => Socket;
}

/// <summary>Makes the client the model is called with: the registered named client when there is a host to register it, otherwise one with the same handler.</summary>
public interface IModelHttpClientFactory : IScopedDependency
{
    /// <summary>A client with no request timeout. The caller owns it and disposes it.</summary>
    HttpClient Create();
}

public sealed class ModelHttpClientFactory(ILifetimeScope scope) : IModelHttpClientFactory
{
    public HttpClient Create()
    {
        var client = scope.TryResolve(out IHttpClientFactory factory) ? factory.CreateClient(ModelHttpClient.Name) : new HttpClient(ModelHttpClient.CreateHandler(), disposeHandler: true);

        client.Timeout = Timeout.InfiniteTimeSpan;

        return client;
    }
}
