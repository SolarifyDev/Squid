using System.Net;
using System.Net.Sockets;

namespace Squid.LinuxTentacleE2ETests.Infrastructure;

/// <summary>
/// An <see cref="HttpListener"/> on a free loopback port. Unlike Halibut it cannot be told to choose the port itself, so one is looked up first and
/// may be taken by something else before it is bound: then another one is tried. Keep the copy in the Windows project the same.
/// </summary>
internal static class LoopbackHttpListener
{
    internal const int Attempts = 5;

    public static HttpListener Start(string host, out int port) => Start(host, FreePort, out port);

    internal static HttpListener Start(string host, Func<int> nextPort, out int port)
    {
        for (var attempt = 1; ; attempt++)
        {
            port = nextPort();
            var listener = new HttpListener();
            listener.Prefixes.Add($"http://{host}:{port}/");

            try
            {
                listener.Start();

                return listener;
            }
            catch (Exception ex) when (attempt < Attempts && IsPortTaken(ex))
            {
                listener.Close();
            }
        }
    }

    internal static int FreePort()
    {
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();

        return ((IPEndPoint)probe.LocalEndpoint).Port;
    }

    // Windows says that the port (32) or the address (183) is in use; elsewhere it is the error of the socket: 98 on Linux, 48 on macOS.
    private static bool IsPortTaken(Exception ex) => ex switch
    {
        SocketException socket => socket.SocketErrorCode == SocketError.AddressAlreadyInUse,
        HttpListenerException http => OperatingSystem.IsWindows() ? http.NativeErrorCode is 32 or 183 : http.NativeErrorCode is 98 or 48 or 10048,
        _ => false
    };
}
