using System.Security.Cryptography.X509Certificates;
using Shouldly;
using Squid.Message.Contracts.Tentacle;
using Squid.Tentacle.Certificate;
using Squid.Tentacle.Configuration;
using Squid.Tentacle.Core;
using Squid.Tentacle.Halibut;
using Squid.Tentacle.Tests.Support;
using Squid.Tentacle.Tests.Support.Fakes;
using Squid.Tentacle.Tests.Support.Rotation;
using Xunit;

namespace Squid.Tentacle.Tests.Halibut;

/// <summary>
/// Fidelity tier: HIGH — the REAL <see cref="TentacleHalibutHost"/> receiving the REAL <see cref="IServerCertificateService"/> call from a
/// real in-process Halibut server over mTLS, with the trust file on real disk. Covers the announcement itself (what is learned and
/// what is refused), that it takes effect on the running agent, that it survives a restart, and the whole rotation for a polling agent.
/// </summary>
[Trait("Category", TentacleTestCategories.Core)]
public sealed class ServerCertificateAnnouncementTests : IAsyncLifetime
{
    private static readonly TimeSpan Short = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan Long = TimeSpan.FromSeconds(20);

    private readonly List<IAsyncDisposable> _disposables = new();
    private readonly List<string> _dirs = new();
    private readonly X509Certificate2 _oldCert = RotationServer.NewCert("CN=old-server");
    private readonly X509Certificate2 _nextCert = RotationServer.NewCert("CN=next-server");
    private readonly X509Certificate2 _agentCert = RotationServer.NewCert("CN=agent");

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (var disposable in _disposables)
            await disposable.DisposeAsync();

        foreach (var dir in _dirs)
            try { Directory.Delete(dir, true); } catch { }
    }

    // ── What an announcement does to a listening agent ───────────────────────────────────────────────────

    [Fact]
    public async Task Announcement_MakesTheRunningListeningAgentTrustTheNextCertificate()
    {
        var host = StartListeningAgent(_oldCert.Thumbprint, NewTrust());
        var oldServer = NewServer(_oldCert);
        var nextServer = NewServer(_nextCert);

        await Should.ThrowAsync<Exception>(() => nextServer.CallListeningAgent(host.ListeningPort, _agentCert.Thumbprint, Short), "before the announcement the next certificate is a stranger");

        var response = await oldServer.AnnounceToListeningAgent(host.ListeningPort, _agentCert.Thumbprint, Announce(_oldCert, next: _nextCert));

        response.Changed.ShouldBeTrue();
        response.TrustedThumbprints.ShouldBe(new[] { _oldCert.Thumbprint, _nextCert.Thumbprint }, ignoreOrder: true);
        (await nextServer.CallListeningAgent(host.ListeningPort, _agentCert.Thumbprint, Long)).ShouldBe(ProcessState.Running);
        (await oldServer.CallListeningAgent(host.ListeningPort, _agentCert.Thumbprint, Long)).ShouldBe(ProcessState.Running);
    }

    [Fact]
    public async Task Announcement_IsIdempotent()
    {
        var host = StartListeningAgent(_oldCert.Thumbprint, NewTrust());
        var oldServer = NewServer(_oldCert);
        var announcement = Announce(_oldCert, next: _nextCert);

        (await oldServer.AnnounceToListeningAgent(host.ListeningPort, _agentCert.Thumbprint, announcement)).Changed.ShouldBeTrue();
        (await oldServer.AnnounceToListeningAgent(host.ListeningPort, _agentCert.Thumbprint, announcement)).Changed.ShouldBeFalse();
    }

    [Fact]
    public async Task Announcement_IsPersisted_SoARestartedAgentStillTrustsTheNextCertificate()
    {
        var dir = NewDir();
        var first = StartListeningAgent(_oldCert.Thumbprint, new ServerTrustSet(new ServerTrustStore(dir)));
        await NewServer(_oldCert).AnnounceToListeningAgent(first.ListeningPort, _agentCert.Thumbprint, Announce(_oldCert, next: _nextCert));
        await first.DisposeAsync();
        _disposables.Remove(first);

        var restarted = StartListeningAgent(_oldCert.Thumbprint, new ServerTrustSet(new ServerTrustStore(dir)));

        (await NewServer(_nextCert).CallListeningAgent(restarted.ListeningPort, _agentCert.Thumbprint, Long)).ShouldBe(ProcessState.Running);
    }

    [Fact]
    public async Task Retiring_ARetiredCertificate_StopsBeingTrusted_AndTheCurrentOneKeepsWorking()
    {
        var host = StartListeningAgent(_oldCert.Thumbprint, NewTrust());
        var oldServer = NewServer(_oldCert);
        var nextServer = NewServer(_nextCert);
        await oldServer.AnnounceToListeningAgent(host.ListeningPort, _agentCert.Thumbprint, Announce(_oldCert, next: _nextCert));

        var response = await nextServer.AnnounceToListeningAgent(host.ListeningPort, _agentCert.Thumbprint, new ServerCertificateAnnouncement { Current = _nextCert.Thumbprint, Retired = { _oldCert.Thumbprint } });

        response.TrustedThumbprints.ShouldBe(new[] { _nextCert.Thumbprint });
        (await nextServer.CallListeningAgent(host.ListeningPort, _agentCert.Thumbprint, Long)).ShouldBe(ProcessState.Running);
        await Should.ThrowAsync<Exception>(() => oldServer.CallListeningAgent(host.ListeningPort, _agentCert.Thumbprint, Short), "the retired (published) certificate must no longer be able to drive this agent");
    }

    [Fact]
    public async Task Retired_StaysRetired_AfterAListeningAgentRestarts_EvenThoughConfigStillNamesIt()
    {
        var dir = NewDir();
        var first = StartListeningAgent(_oldCert.Thumbprint, new ServerTrustSet(new ServerTrustStore(dir)));
        await NewServer(_oldCert).AnnounceToListeningAgent(first.ListeningPort, _agentCert.Thumbprint, Announce(_oldCert, next: _nextCert));
        await NewServer(_nextCert).AnnounceToListeningAgent(first.ListeningPort, _agentCert.Thumbprint, new ServerCertificateAnnouncement { Current = _nextCert.Thumbprint, Retired = { _oldCert.Thumbprint } });
        await first.DisposeAsync();
        _disposables.Remove(first);

        var restarted = StartListeningAgent(_oldCert.Thumbprint, new ServerTrustSet(new ServerTrustStore(dir)));

        (await NewServer(_nextCert).CallListeningAgent(restarted.ListeningPort, _agentCert.Thumbprint, Long)).ShouldBe(ProcessState.Running);
        await Should.ThrowAsync<Exception>(() => NewServer(_oldCert).CallListeningAgent(restarted.ListeningPort, _agentCert.Thumbprint, Short), "a restart must not bring a retired certificate back just because the config still lists it");
    }

    [Fact]
    public async Task Retired_StaysRetired_AfterAPollingAgentRestarts_AndItPinsTheCurrentCertificate()
    {
        var dir = NewDir();
        var server = NewServer(_oldCert);
        var first = StartPollingAgent(server, _oldCert.Thumbprint, new ServerTrustSet(new ServerTrustStore(dir)));
        await server.AnnounceToPollingAgent("sub-1", _agentCert.Thumbprint, Announce(_oldCert, next: _nextCert));
        await server.Restart(_nextCert);
        (await server.CallPollingAgent("sub-1", _agentCert.Thumbprint, Long)).ShouldBe(ProcessState.Running);
        await server.AnnounceToPollingAgent("sub-1", _agentCert.Thumbprint, new ServerCertificateAnnouncement { Current = _nextCert.Thumbprint, Retired = { _oldCert.Thumbprint } });
        await first.DisposeAsync();
        _disposables.Remove(first);

        var restarted = StartPollingAgent(server, _oldCert.Thumbprint, new ServerTrustSet(new ServerTrustStore(dir)), followEvery: TimeSpan.FromHours(1));

        restarted.PollPins.ShouldBe(new[] { _nextCert.Thumbprint }, "the initial pin (the follower is effectively off) must not be the retired configured thumbprint");
        (await CallUntilRunning(server)).ShouldBe(ProcessState.Running);
        restarted.IsTrusted(_oldCert.Thumbprint).ShouldBeFalse();

        await server.Restart(_oldCert);

        await Should.ThrowAsync<Exception>(() => server.CallPollingAgent("sub-1", _agentCert.Thumbprint, Short), "the retired certificate must not be able to serve the restarted agent");
    }

    [Fact]
    public async Task AgentTrustingTwoServers_KeepsBothServersAnnouncements_AndBothCanStillReachIt()
    {
        var dir = NewDir();
        using var otherCurrent = RotationServer.NewCert("CN=other-server");
        using var otherNext = RotationServer.NewCert("CN=other-next");
        var host = StartListeningAgent($"{_oldCert.Thumbprint},{otherCurrent.Thumbprint}", new ServerTrustSet(new ServerTrustStore(dir)));

        await NewServer(_oldCert).AnnounceToListeningAgent(host.ListeningPort, _agentCert.Thumbprint, Announce(_oldCert, next: _nextCert));
        var response = await NewServer(otherCurrent).AnnounceToListeningAgent(host.ListeningPort, _agentCert.Thumbprint, Announce(otherCurrent, next: otherNext));

        response.TrustedThumbprints.ShouldBe(new[] { _oldCert.Thumbprint, otherCurrent.Thumbprint, _nextCert.Thumbprint, otherNext.Thumbprint });
        (await NewServer(_nextCert).CallListeningAgent(host.ListeningPort, _agentCert.Thumbprint, Long)).ShouldBe(ProcessState.Running);
        (await NewServer(otherNext).CallListeningAgent(host.ListeningPort, _agentCert.Thumbprint, Long)).ShouldBe(ProcessState.Running);
    }

    [Fact]
    public async Task Announcement_CannotRetireItsOwnCurrentCertificate()
    {
        var host = StartListeningAgent(_oldCert.Thumbprint, NewTrust());
        var oldServer = NewServer(_oldCert);

        var response = await oldServer.AnnounceToListeningAgent(host.ListeningPort, _agentCert.Thumbprint, new ServerCertificateAnnouncement { Current = _oldCert.Thumbprint, Retired = { _oldCert.Thumbprint } });

        response.TrustedThumbprints.ShouldContain(_oldCert.Thumbprint, "an announcement must not be able to leave the agent trusting nothing the server presents");
        (await oldServer.CallListeningAgent(host.ListeningPort, _agentCert.Thumbprint, Long)).ShouldBe(ProcessState.Running);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not-a-thumbprint")]
    [InlineData("ABC")]
    public async Task Announcement_WithoutAValidCurrentThumbprint_ChangesNothing(string current)
    {
        var dir = NewDir();
        var host = StartListeningAgent(_oldCert.Thumbprint, new ServerTrustSet(new ServerTrustStore(dir)));
        var oldServer = NewServer(_oldCert);

        var response = await oldServer.AnnounceToListeningAgent(host.ListeningPort, _agentCert.Thumbprint, new ServerCertificateAnnouncement { Current = current, Next = { _nextCert.Thumbprint } });

        response.Changed.ShouldBeFalse();
        response.TrustedThumbprints.ShouldBe(new[] { _oldCert.Thumbprint });
        new ServerTrustStore(dir).Load().ShouldBeEmpty();
    }

    [Fact]
    public async Task Announcement_DropsMalformedNextEntries_AndCapsTheCount()
    {
        var host = StartListeningAgent(_oldCert.Thumbprint, NewTrust());
        var oldServer = NewServer(_oldCert);
        var many = Enumerable.Range(1, 9).Select(i => new string((char)('0' + i), 40)).ToList();

        var response = await oldServer.AnnounceToListeningAgent(host.ListeningPort, _agentCert.Thumbprint, new ServerCertificateAnnouncement { Current = _oldCert.Thumbprint, Next = new List<string>(many) { "junk" } });

        response.TrustedThumbprints.Count.ShouldBeLessThanOrEqualTo(ServerThumbprintFormat.MaxAnnounced + 1);
        response.TrustedThumbprints.ShouldNotContain("junk");
    }

    // ── Capabilities: how the server learns what an agent trusts ─────────────────────────────────────────

    [Fact]
    public void Capabilities_AdvertiseTheServiceAndReportTheTrustedThumbprints_OnlyWhenTheAgentHostsIt()
    {
        var trust = new ServerTrustSet(null);
        trust.SetConfigured(new[] { "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA" });

        var hosting = new CapabilitiesService(metadata: null, advertiseScriptServiceV2: false, trust).GetCapabilities(new CapabilitiesRequest());
        var oldStyle = new CapabilitiesService(metadata: null, advertiseScriptServiceV2: false).GetCapabilities(new CapabilitiesRequest());

        hosting.SupportedServices.ShouldContain(ServerCertificateCapabilities.V1);
        hosting.Metadata[ServerCertificateCapabilities.TrustMetadataKey].ShouldBe("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA");
        oldStyle.SupportedServices.ShouldNotContain(ServerCertificateCapabilities.V1, "an agent that does not host the service must not advertise it");
        oldStyle.Metadata.ShouldNotContainKey(ServerCertificateCapabilities.TrustMetadataKey);
    }

    [Fact]
    public void Capabilities_AgentThatCannotFollowARotation_DoesNotAdvertiseTheService()
    {
        var trust = new ServerTrustSet(null);
        trust.SetConfigured(new[] { "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA" });
        trust.CanFollowRotation = false;

        var response = new CapabilitiesService(metadata: null, advertiseScriptServiceV2: false, trust).GetCapabilities(new CapabilitiesRequest());

        response.SupportedServices.ShouldNotContain(ServerCertificateCapabilities.V1, "advertising it would let the server count this agent as ready and strand it on promotion");
        response.SupportedServices.ShouldContain("IScriptService/v1");
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void PollingAgent_ThroughAProxy_CannotFollowARotation_ButADirectOneCan(bool viaProxy, bool expectedCanFollow)
    {
        var trust = NewTrust();
        var settings = new TentacleSettings { ServerCommsUrl = "https://localhost:1/", Proxy = viaProxy ? new ProxySettings { Host = "127.0.0.1", Port = 1 } : new ProxySettings() };
        var host = NewHost(settings, trust);

        host.StartPolling(_oldCert.Thumbprint, "sub-1");

        trust.CanFollowRotation.ShouldBe(expectedCanFollow);
    }

    [Fact]
    public void WireContract_StringsArePinned()
    {
        ServerCertificateCapabilities.V1.ShouldBe("IServerCertificateService/v1");
        ServerCertificateCapabilities.TrustMetadataKey.ShouldBe("serverTrust");
    }

    // ── The whole rotation for a polling agent ───────────────────────────────────────────────────────────

    [Fact]
    public async Task PollingAgent_LearnsTheNextCertificate_AndKeepsWorkingWhenTheServerSwitches()
    {
        var dir = NewDir();
        var server = NewServer(_oldCert);
        var host = StartPollingAgent(server, _oldCert.Thumbprint, new ServerTrustSet(new ServerTrustStore(dir)));
        (await server.CallPollingAgent("sub-1", _agentCert.Thumbprint, Long)).ShouldBe(ProcessState.Running);

        await server.AnnounceToPollingAgent("sub-1", _agentCert.Thumbprint, Announce(_oldCert, next: _nextCert));
        (await server.CallPollingAgent("sub-1", _agentCert.Thumbprint, Long)).ShouldBe(ProcessState.Running);

        await server.Restart(_nextCert);

        (await server.CallPollingAgent("sub-1", _agentCert.Thumbprint, Long)).ShouldBe(ProcessState.Running);
        host.PollPins.ShouldBe(new[] { _nextCert.Thumbprint });

        await server.AnnounceToPollingAgent("sub-1", _agentCert.Thumbprint, new ServerCertificateAnnouncement { Current = _nextCert.Thumbprint, Retired = { _oldCert.Thumbprint } });
        new ServerTrustStore(dir).Load().ShouldBe(new[] { _nextCert.Thumbprint });
        host.IsTrusted(_oldCert.Thumbprint).ShouldBeFalse("retiring the old certificate drops it from the running agent's trust list");
    }

    [Fact]
    public async Task PollingAgent_NeverToldAboutTheNextCertificate_IsNotWidenedBySomeoneElsesCertificate()
    {
        var server = NewServer(_oldCert);
        var host = StartPollingAgent(server, _oldCert.Thumbprint, NewTrust());
        await server.CallPollingAgent("sub-1", _agentCert.Thumbprint, Long);

        await server.Restart(_nextCert);
        await host.RepinTargetsAsync(CancellationToken.None);

        await Should.ThrowAsync<Exception>(() => server.CallPollingAgent("sub-1", _agentCert.Thumbprint, Short));
        host.PollPins.ShouldBe(new[] { _oldCert.Thumbprint });
    }

    // ── Helpers ──────────────────────────────────────────────────────────────────────────────────────────

    // The replaced agent's last poll connection can swallow one request while it shuts down; the restarted agent answers the retry.
    private async Task<ProcessState> CallUntilRunning(RotationServer server)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await server.CallPollingAgent("sub-1", _agentCert.Thumbprint, Long);
            }
            catch (Exception) when (attempt < 5)
            {
                await Task.Delay(500);
            }
        }
    }

    private static ServerCertificateAnnouncement Announce(X509Certificate2 current, X509Certificate2 next) => new() { Current = current.Thumbprint, Next = { next.Thumbprint } };

    private RotationServer NewServer(X509Certificate2 cert)
    {
        var server = new RotationServer(cert);

        server.TrustAgent(_agentCert.Thumbprint);
        _disposables.Add(server);

        return server;
    }

    private TentacleHalibutHost StartPollingAgent(RotationServer server, string configuredThumbprint, ServerTrustSet trust, TimeSpan? followEvery = null)
    {
        var host = NewHost(new TentacleSettings { ServerCommsUrl = server.Url.ToString() }, trust);

        host.PinRecheckInterval = followEvery ?? TimeSpan.FromMilliseconds(200);
        host.ProbeTimeout = TimeSpan.FromSeconds(2);
        host.StartPolling(configuredThumbprint, "sub-1");

        return host;
    }

    private TentacleHalibutHost StartListeningAgent(string configuredThumbprint, ServerTrustSet trust)
    {
        var host = NewHost(new TentacleSettings(), trust);

        host.StartListening(0, configuredThumbprint);

        return host;
    }

    private TentacleHalibutHost NewHost(TentacleSettings settings, ServerTrustSet trust)
    {
        var script = TentacleApp.BuildScriptService(new FakeScriptBackend());
        var host = new TentacleHalibutHost(_agentCert, script, settings, new CapabilitiesService(metadata: null, advertiseScriptServiceV2: false, trust), serverTrust: trust);

        _disposables.Add(host);

        return host;
    }

    private ServerTrustSet NewTrust() => new(new ServerTrustStore(NewDir()));

    private string NewDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"squid-announce-{Guid.NewGuid():N}");

        Directory.CreateDirectory(dir);
        _dirs.Add(dir);

        return dir;
    }
}
