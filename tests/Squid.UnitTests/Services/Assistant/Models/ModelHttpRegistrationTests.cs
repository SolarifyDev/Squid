using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using Correlate;
using Microsoft.Extensions.DependencyInjection;
using Squid.Api.Extensions;
using Squid.Core.Services.Http;

namespace Squid.UnitTests.Services.Assistant.Models;

/// <summary>The seam: the named client the API registers is the one with the model's handler. A real loopback server answers 307 and the client must hand that back rather than follow it.</summary>
public class ModelHttpRegistrationTests
{
    [Fact]
    public async Task TheRegisteredModelClient_NeverFollowsARedirect_WhileTheDefaultClientStillDoes()
    {
        var targetHits = 0;
        var moverRequests = new List<string>();
        using var target = new Server(_ => Interlocked.Increment(ref targetHits));
        using var mover = new Server(request => { lock (moverRequests) moverRequests.Add(request); }, $"HTTP/1.1 307 Temporary Redirect\r\nLocation: {target.Url}/next\r\nContent-Length: 0\r\n\r\n");
        var services = new ServiceCollection();

        services.AddSingleton<ICorrelationContextAccessor>(new FixedCorrelation());
        services.AddHttpClientInternal();

        using var provider = services.BuildServiceProvider();
        var factory = provider.GetRequiredService<IHttpClientFactory>();

        using var model = factory.CreateClient(ModelHttpClient.Name);
        using var refused = await model.PostAsync(mover.Url, new StringContent("{}"));

        refused.StatusCode.ShouldBe(HttpStatusCode.TemporaryRedirect, "the redirect is handed back, not followed");
        targetHits.ShouldBe(0);
        moverRequests.Single().ShouldNotContain("corr-7f3a", Case.Insensitive, "the model is a third party: no correlation id goes to it");

        using var ordinary = factory.CreateClient();
        using var followed = await ordinary.PostAsync(mover.Url, new StringContent("{}"));

        targetHits.ShouldBeGreaterThan(0, "the default client follows redirects: only the model's must not");
        moverRequests.Last().ShouldContain("corr-7f3a", Case.Insensitive, "the ordinary client still carries the correlation id");
    }

    private sealed class FixedCorrelation : ICorrelationContextAccessor
    {
        public CorrelationContext CorrelationContext { get; set; } = new CorrelationContext { CorrelationId = "corr-7f3a" };
    }

    private sealed class Server : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);

        public Server(Action<string> onRequest, string answer = null)
        {
            _listener.Start();
            _ = Task.Run(async () =>
            {
                while (true)
                {
                    using var socket = await _listener.AcceptSocketAsync();
                    await using var stream = new NetworkStream(socket);
                    var buffer = new byte[8192];
                    var read = await stream.ReadAsync(buffer);

                    onRequest(Encoding.UTF8.GetString(buffer, 0, read));
                    await stream.WriteAsync(Encoding.UTF8.GetBytes(answer ?? "HTTP/1.1 200 OK\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"));
                }
            });
        }

        public string Url => $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}";

        public void Dispose() => _listener.Stop();
    }
}
