using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Halibut;
using Halibut.Diagnostics;
using Squid.Message.Contracts.Tentacle;

namespace Squid.Tentacle.Tests.Support.Rotation;

/// <summary>
/// A REAL in-process Halibut server runtime standing in for the Squid server: it presents one certificate on a loopback
/// port (polling listener) and can dial out to a listening agent. <see cref="Restart"/> swaps the certificate on the SAME
/// port, which is what a server restart after the operator promotes the next certificate looks like to an agent.
/// </summary>
public sealed class RotationServer : IAsyncDisposable
{
    private static readonly TimeSpan PortReleaseLimit = TimeSpan.FromSeconds(10);

    private readonly HalibutTimeoutsAndLimits _limits = ShortLimits();
    private readonly HashSet<string> _trustedAgents = new();
    private HalibutRuntime _runtime;

    public RotationServer(X509Certificate2 cert)
    {
        Cert = cert;
        _runtime = Build(cert);
        Port = _runtime.Listen(new IPEndPoint(IPAddress.Loopback, 0));
    }

    public int Port { get; }

    public X509Certificate2 Cert { get; private set; }

    public Uri Url => new($"https://localhost:{Port}/");

    public void TrustAgent(string agentThumbprint)
    {
        _trustedAgents.Add(agentThumbprint);
        _runtime.Trust(agentThumbprint);
    }

    public async Task Restart(X509Certificate2 newCert)
    {
        await _runtime.DisposeAsync().ConfigureAwait(false);

        Cert = newCert;
        _runtime = Build(newCert);

        foreach (var agent in _trustedAgents)
            _runtime.Trust(agent);

        await ListenAgainAsync(_runtime, Port).ConfigureAwait(false);
    }

    /// <summary>One V1 call to a polling agent; the fake backend answers Running.</summary>
    public async Task<ProcessState> CallPollingAgent(string subscriptionId, string agentThumbprint, TimeSpan timeout)
    {
        var endpoint = new ServiceEndPoint(new Uri($"poll://{subscriptionId}/"), agentThumbprint, _limits);

        return await CallAsync(endpoint, timeout).ConfigureAwait(false);
    }

    /// <summary>One V1 call to a listening agent, dialled with THIS server's certificate.</summary>
    public async Task<ProcessState> CallListeningAgent(int agentPort, string agentThumbprint, TimeSpan timeout)
    {
        var endpoint = new ServiceEndPoint(new Uri($"https://localhost:{agentPort}/"), agentThumbprint, _limits);

        return await CallAsync(endpoint, timeout).ConfigureAwait(false);
    }

    public async Task<ServerCertificateAnnouncementResponse> AnnounceToListeningAgent(int agentPort, string agentThumbprint, ServerCertificateAnnouncement announcement)
    {
        var endpoint = new ServiceEndPoint(new Uri($"https://localhost:{agentPort}/"), agentThumbprint, _limits);

        return await _runtime.CreateAsyncClient<IServerCertificateService, IAsyncServerCertificateService>(endpoint).AnnounceAsync(announcement).WaitAsync(TimeSpan.FromSeconds(20)).ConfigureAwait(false);
    }

    public async Task<ServerCertificateAnnouncementResponse> AnnounceToPollingAgent(string subscriptionId, string agentThumbprint, ServerCertificateAnnouncement announcement)
    {
        var endpoint = new ServiceEndPoint(new Uri($"poll://{subscriptionId}/"), agentThumbprint, _limits);

        return await _runtime.CreateAsyncClient<IServerCertificateService, IAsyncServerCertificateService>(endpoint).AnnounceAsync(announcement).WaitAsync(TimeSpan.FromSeconds(20)).ConfigureAwait(false);
    }

    private async Task<ProcessState> CallAsync(ServiceEndPoint endpoint, TimeSpan timeout)
    {
        using var cts = new CancellationTokenSource(timeout);

        var client = _runtime.CreateAsyncClient<IScriptService, IAsyncScriptService>(endpoint);

        var status = await client.GetStatusAsync(new ScriptStatusRequest(new ScriptTicket("fake-ticket"), 0)).WaitAsync(cts.Token).ConfigureAwait(false);

        return status.State;
    }

    public async ValueTask DisposeAsync() => await _runtime.DisposeAsync().ConfigureAwait(false);

    private HalibutRuntime Build(X509Certificate2 cert) => new HalibutRuntimeBuilder().WithServerCertificate(cert).WithHalibutTimeoutsAndLimits(_limits).Build();

    private static HalibutTimeoutsAndLimits ShortLimits()
    {
        var limits = HalibutTimeoutsAndLimits.RecommendedValues();

        limits.PollingRequestQueueTimeout = TimeSpan.FromSeconds(6);
        limits.TcpClientConnectTimeout = TimeSpan.FromSeconds(3);
        limits.RetryCountLimit = 1;
        limits.ConnectionErrorRetryTimeout = TimeSpan.FromSeconds(3);

        return limits;
    }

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
                await Task.Delay(10).ConfigureAwait(false);
            }
        }
    }

    public static X509Certificate2 NewCert(string subject)
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest(subject, rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1));

        return X509CertificateLoader.LoadPkcs12(cert.Export(X509ContentType.Pfx), null);
    }
}
