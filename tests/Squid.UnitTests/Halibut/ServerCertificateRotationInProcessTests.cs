using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Halibut;
using Halibut.Diagnostics;
using Halibut.ServiceModel;
using Squid.Core.Halibut;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DeploymentExecution.Tentacle;
using Squid.Core.Services.DeploymentExecution.Transport;
using Squid.Message.Contracts.Tentacle;
using Squid.Message.Models.Server;
using Squid.Tentacle.Certificate;
using Squid.Tentacle.Configuration;
using Squid.Tentacle.Core;
using Squid.Tentacle.Halibut;

namespace Squid.UnitTests.Halibut;

/// <summary>
/// Fidelity tier: HIGH — the server's REAL health-check strategy, announcer and Halibut client factory against a REAL in-process
/// Halibut server runtime over mTLS, talking to the REAL Tentacle host (or, for the old-agent cases, a real Halibut agent that
/// predates rotation). The server "restarts with the next certificate" by rebuilding its runtime on the same port, exactly what
/// promoting a rotated certificate does to a running fleet.
/// </summary>
public sealed class ServerCertificateRotationInProcessTests : IAsyncLifetime
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(25);

    private readonly List<IAsyncDisposable> _disposables = new();
    private readonly List<string> _dirs = new();
    private readonly X509Certificate2 _oldCert = NewCert("CN=old-server");
    private readonly X509Certificate2 _nextCert = NewCert("CN=next-server");
    private readonly X509Certificate2 _agentCert = NewCert("CN=agent");
    private readonly InMemoryMachineRuntimeCapabilitiesCache _cache = new();

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (var disposable in _disposables)
            await disposable.DisposeAsync();

        foreach (var dir in _dirs)
            try { Directory.Delete(dir, true); } catch { }
    }

    // ── New agent, new server: the whole rotation ────────────────────────────────────────────────────────

    [Fact]
    public async Task NewAgent_LearnsTheNextCertificate_FollowsThePromotion_AndDropsTheRetiredOne()
    {
        var server = NewServer(_oldCert);
        var trust = NewTrust();
        var agent = StartPollingAgent(server, _oldCert.Thumbprint, trust);

        var duringRotation = await HealthCheck(server, Identity(_oldCert, next: _nextCert));

        duringRotation.Healthy.ShouldBeTrue(duringRotation.Detail);
        trust.Effective.ShouldBe(new[] { _oldCert.Thumbprint, _nextCert.Thumbprint }, "the health check told the agent about the next certificate");

        await server.Restart(_nextCert);

        var afterPromotion = await HealthCheck(server, Identity(_nextCert, next: null, retired: _oldCert));

        afterPromotion.Healthy.ShouldBeTrue(afterPromotion.Detail);
        agent.PollPins.ShouldBe(new[] { _nextCert.Thumbprint }, "the agent followed the server to the new certificate with no restart");
        trust.Effective.ShouldBe(new[] { _nextCert.Thumbprint }, "the retired certificate is no longer trusted by the running agent");
    }

    [Fact]
    public async Task NewAgent_ServerWithoutRotation_SendsNothingAndChangesNothing()
    {
        var server = NewServer(_oldCert);
        var trust = NewTrust();
        StartPollingAgent(server, _oldCert.Thumbprint, trust);
        var factory = new CountingFactory(server.Runtime);

        var result = await HealthCheck(server, Identity(_oldCert, next: null), factory);

        result.Healthy.ShouldBeTrue(result.Detail);
        factory.AnnounceClients.ShouldBe(0, "a server with no rotation configured must never send an announcement");
        trust.Effective.ShouldBe(new[] { _oldCert.Thumbprint });
    }

    // ── Old agent, new server: nothing breaks, and the operator can see why promotion is not yet safe ────

    [Fact]
    public async Task OldAgent_KeepsWorking_BeforeDuringAndAfterTheRotationStarts_AndIsReportedUnsupported()
    {
        var server = NewServer(_oldCert);
        StartOldPollingAgent(server, _oldCert.Thumbprint);
        var factory = new CountingFactory(server.Runtime);

        var before = await HealthCheck(server, Identity(_oldCert, next: null), factory);
        await server.Restart(_oldCert);
        var during = await HealthCheck(server, Identity(_oldCert, next: _nextCert), factory);

        before.Healthy.ShouldBeTrue(before.Detail);
        during.Healthy.ShouldBeTrue("an agent that predates rotation must keep working when a rotation is configured: " + during.Detail);
        factory.AnnounceClients.ShouldBe(0, "an agent that does not advertise the service is never sent an announcement");
        ServerCertificateRotationPolicy.Classify(Identity(_oldCert, next: _nextCert), _cache.TryGet(1)).ShouldBe(ServerCertificateRotationState.Unsupported);
    }

    [Fact]
    public async Task OldAgent_IsNotWidened_ByTheServerSwitchingCertificates()
    {
        var server = NewServer(_oldCert);
        StartOldPollingAgent(server, _oldCert.Thumbprint);
        (await HealthCheck(server, Identity(_oldCert, next: _nextCert))).Healthy.ShouldBeTrue();

        await server.Restart(_nextCert);

        var result = await HealthCheck(server, Identity(_nextCert, next: null), timeout: TimeSpan.FromSeconds(8));

        result.Healthy.ShouldBeFalse("an old agent never learns the next certificate, so it must not accept it: this is why promotion waits for every agent to confirm");
    }

    // ── Polling through an HTTP proxy: it cannot probe, so it must not be reported as ready ──────────────

    [Fact]
    public async Task ProxiedPollingAgent_KeepsWorking_ButIsReportedUnsupported_SoPromotionIsBlocked()
    {
        var server = NewServer(_oldCert);
        var proxy = new ConnectProxy();
        _disposables.Add(proxy);
        var factory = new CountingFactory(server.Runtime);
        StartPollingAgent(server, _oldCert.Thumbprint, NewTrust(), new ProxySettings { Host = "127.0.0.1", Port = proxy.Port });

        var result = await HealthCheck(server, Identity(_oldCert, next: _nextCert), factory);

        result.Healthy.ShouldBeTrue("polling through the proxy keeps working: " + result.Detail);
        proxy.Tunnels.ShouldBeGreaterThan(0, "the agent really did poll through the proxy");
        factory.AnnounceClients.ShouldBe(0, "an agent that cannot follow a switch is never sent a next certificate");
        ServerCertificateRotationPolicy.Classify(Identity(_oldCert, next: _nextCert), _cache.TryGet(1)).ShouldBe(ServerCertificateRotationState.Unsupported);
    }

    [Fact]
    public async Task DirectPollingAgent_StillAdvertisesTheService_AndIsAnnouncedTo()
    {
        var server = NewServer(_oldCert);
        var trust = NewTrust();
        StartPollingAgent(server, _oldCert.Thumbprint, trust);

        (await HealthCheck(server, Identity(_oldCert, next: _nextCert))).Healthy.ShouldBeTrue();

        trust.Effective.ShouldBe(new[] { _oldCert.Thumbprint, _nextCert.Thumbprint });
        ServerCertificateRotationPolicy.Classify(Identity(_oldCert, next: _nextCert), _cache.TryGet(1)).ShouldNotBe(ServerCertificateRotationState.Unsupported, "an agent that can follow a switch advertises the service");
    }

    // ── Helpers ──────────────────────────────────────────────────────────────────────────────────────────

    private async Task<HealthCheckResult> HealthCheck(InProcessServer server, IServerCertificateIdentity identity, IServerCertificateClientFactory announceFactory = null, TimeSpan? timeout = null)
    {
        var halibut = new HalibutClientFactory(server.Runtime);
        var announcer = new ServerCertificateAnnouncer(identity, announceFactory ?? halibut, new ServerCertificateAnnouncementMemo());
        var strategy = new Squid.Core.Services.DeploymentExecution.Tentacle.TentacleHealthCheckStrategy(halibut, new CachingRecorder(_cache), certificateAnnouncer: announcer);
        var machine = new Machine { Id = 1, Endpoint = $"{{\"CommunicationStyle\":\"TentaclePolling\",\"SubscriptionId\":\"sub-1\",\"Thumbprint\":\"{_agentCert.Thumbprint}\"}}" };

        using var cts = new CancellationTokenSource(timeout ?? Wait);

        try
        {
            return await strategy.CheckHealthAsync(machine, null, cts.Token);
        }
        catch (OperationCanceledException)
        {
            return new HealthCheckResult(false, "timed out");
        }
    }

    private InProcessServer NewServer(X509Certificate2 cert)
    {
        var server = new InProcessServer(cert, _agentCert.Thumbprint);

        _disposables.Add(server);

        return server;
    }

    private TentacleHalibutHost StartPollingAgent(InProcessServer server, string configuredThumbprint, ServerTrustSet trust, ProxySettings proxy = null)
    {
        var host = new TentacleHalibutHost(_agentCert, new NoopScriptService(), new TentacleSettings { ServerCommsUrl = server.Url, Proxy = proxy ?? new ProxySettings() }, new CapabilitiesService(metadata: null, advertiseScriptServiceV2: false, trust), serverTrust: trust);

        host.PinRecheckInterval = TimeSpan.FromMilliseconds(200);
        host.ProbeTimeout = TimeSpan.FromSeconds(2);
        host.StartPolling(configuredThumbprint, "sub-1");
        _disposables.Add(host);

        return host;
    }

    // An agent built before certificate rotation existed: capabilities and script service only, one pinned thumbprint.
    private void StartOldPollingAgent(InProcessServer server, string pinnedThumbprint)
    {
        var services = new DelegateServiceFactory();

        services.Register<ICapabilitiesService, ICapabilitiesServiceAsync>(() => new OldCapabilities());

        var runtime = new HalibutRuntimeBuilder().WithServiceFactory(services).WithServerCertificate(_agentCert).Build();
        var stop = new CancellationTokenSource();

        runtime.Trust(pinnedThumbprint);
        runtime.Poll(new Uri("poll://sub-1/"), new ServiceEndPoint(new Uri(server.Url), pinnedThumbprint, HalibutTimeoutsAndLimits.RecommendedValues()), stop.Token);

        _disposables.Add(new Disposer(async () => { stop.Cancel(); await runtime.DisposeAsync(); }));
    }

    private ServerTrustSet NewTrust()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"squid-rot-{Guid.NewGuid():N}");

        Directory.CreateDirectory(dir);
        _dirs.Add(dir);

        return new ServerTrustSet(new ServerTrustStore(dir));
    }

    private static IServerCertificateIdentity Identity(X509Certificate2 current, X509Certificate2 next, X509Certificate2 retired = null)
    {
        var mock = new Mock<IServerCertificateIdentity>();

        mock.SetupGet(i => i.Current).Returns(current.Thumbprint);
        mock.SetupGet(i => i.Next).Returns(next?.Thumbprint);
        mock.SetupGet(i => i.Retired).Returns(retired == null ? Array.Empty<string>() : new[] { retired.Thumbprint });

        return mock.Object;
    }

    private static X509Certificate2 NewCert(string subject)
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest(subject, rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1));

        return X509CertificateLoader.LoadPkcs12(cert.Export(X509ContentType.Pfx), null);
    }

    private sealed class InProcessServer : IAsyncDisposable
    {
        private static readonly TimeSpan PortReleaseLimit = TimeSpan.FromSeconds(10);

        private readonly int _port;
        private readonly string _agentThumbprint;

        public InProcessServer(X509Certificate2 cert, string agentThumbprint)
        {
            _agentThumbprint = agentThumbprint;
            Runtime = Build(cert);
            _port = Runtime.Listen(new IPEndPoint(IPAddress.Loopback, 0));
        }

        public HalibutRuntime Runtime { get; private set; }

        public string Url => $"https://localhost:{_port}/";

        public async Task Restart(X509Certificate2 cert)
        {
            await Runtime.DisposeAsync();

            Runtime = Build(cert);
            await ListenAgainAsync(Runtime, _port);
        }

        private HalibutRuntime Build(X509Certificate2 cert)
        {
            var limits = HalibutTimeoutsAndLimits.RecommendedValues();

            limits.PollingRequestQueueTimeout = TimeSpan.FromSeconds(8);

            var runtime = new HalibutRuntimeBuilder().WithServiceFactory(new DelegateServiceFactory()).WithServerCertificate(cert).WithHalibutTimeoutsAndLimits(limits).Build();

            runtime.Trust(_agentThumbprint);

            return runtime;
        }

        public async ValueTask DisposeAsync() => await Runtime.DisposeAsync();

        // A process that a parallel test starts holds a copy of every open socket until it runs its own program, so the port of a listener just closed can stay taken for a moment.
        private static async Task ListenAgainAsync(HalibutRuntime runtime, int port)
        {
            var clock = Stopwatch.StartNew();

            while (true)
            {
                try
                {
                    runtime.Listen(new IPEndPoint(IPAddress.Loopback, port));

                    return;
                }
                catch (SocketException e) when (e.SocketErrorCode == SocketError.AddressAlreadyInUse && clock.Elapsed < PortReleaseLimit)
                {
                    await Task.Delay(10);
                }
            }
        }
    }

    // A minimal HTTP CONNECT proxy: enough for Halibut's proxied polling, and counts the tunnels it opened.
    private sealed class ConnectProxy : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private int _tunnels;

        public ConnectProxy()
        {
            _listener.Start();
            _ = Task.Run(AcceptLoop);
        }

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        public int Tunnels => _tunnels;

        private async Task AcceptLoop()
        {
            try
            {
                while (!_stop.IsCancellationRequested)
                {
                    var client = await _listener.AcceptTcpClientAsync(_stop.Token);

                    _ = Task.Run(() => Tunnel(client));
                }
            }
            catch (Exception) when (_stop.IsCancellationRequested)
            {
            }
        }

        private async Task Tunnel(TcpClient client)
        {
            try
            {
                using (client)
                {
                    var stream = client.GetStream();
                    var target = (await ReadHeaders(stream)).Split(' ')[1].Split(':');

                    using var upstream = new TcpClient();
                    await upstream.ConnectAsync(target[0], int.Parse(target[1]), _stop.Token);
                    await stream.WriteAsync(System.Text.Encoding.ASCII.GetBytes("HTTP/1.1 200 Connection established\r\n\r\n"), _stop.Token);
                    Interlocked.Increment(ref _tunnels);

                    var upstreamStream = upstream.GetStream();

                    await Task.WhenAny(stream.CopyToAsync(upstreamStream, _stop.Token), upstreamStream.CopyToAsync(stream, _stop.Token));
                }
            }
            catch (Exception)
            {
            }
        }

        private async Task<string> ReadHeaders(NetworkStream stream)
        {
            var text = new System.Text.StringBuilder();
            var one = new byte[1];

            while (!text.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal) && await stream.ReadAsync(one, _stop.Token) == 1)
                text.Append((char)one[0]);

            return text.ToString();
        }

        public ValueTask DisposeAsync()
        {
            _stop.Cancel();
            _listener.Stop();

            return ValueTask.CompletedTask;
        }
    }

    private sealed class CachingRecorder(IMachineRuntimeCapabilitiesCache cache) : IMachineCapabilitiesRecorder
    {
        public Task<MachineRuntimeCapabilities> RecordAsync(int machineId, CapabilitiesResponse response, CancellationToken ct)
        {
            cache.Store(machineId, response.Metadata, response.AgentVersion, response.SupportedServices, DateTimeOffset.UtcNow);

            return Task.FromResult(cache.TryGet(machineId));
        }
    }

    private sealed class CountingFactory(HalibutRuntime runtime) : IServerCertificateClientFactory
    {
        public int AnnounceClients { get; private set; }

        public IAsyncServerCertificateService CreateServerCertificateClient(ServiceEndPoint endpoint)
        {
            AnnounceClients++;

            return runtime.CreateAsyncClient<IServerCertificateService, IAsyncServerCertificateService>(endpoint);
        }
    }

    private sealed class OldCapabilities : ICapabilitiesServiceAsync
    {
        public Task<CapabilitiesResponse> GetCapabilitiesAsync(CapabilitiesRequest request, CancellationToken ct)
            => Task.FromResult(new CapabilitiesResponse { AgentVersion = "1.9.0", SupportedServices = new List<string> { "IScriptService/v1", "ICapabilitiesService/v1" } });
    }

    private sealed class NoopScriptService : IScriptService
    {
        public ScriptStatusResponse StartScript(StartScriptCommand command) => throw new NotSupportedException();
        public ScriptStatusResponse GetStatus(ScriptStatusRequest request) => throw new NotSupportedException();
        public ScriptStatusResponse CompleteScript(CompleteScriptCommand command) => throw new NotSupportedException();
        public ScriptStatusResponse CancelScript(CancelScriptCommand command) => throw new NotSupportedException();
    }

    private sealed class Disposer(Func<Task> dispose) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync() => await dispose();
    }
}
