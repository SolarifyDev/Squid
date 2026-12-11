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
/// Fidelity tier: HIGH — the REAL <see cref="TentacleHalibutHost"/> against a REAL in-process Halibut server runtime over mTLS
/// on loopback. The server restarting with a different certificate on the same port is exactly what promoting a rotated
/// server certificate looks like to a running agent.
/// </summary>
[Trait("Category", TentacleTestCategories.Core)]
public sealed class ServerCertificateRotationTests : IAsyncLifetime
{
    private static readonly TimeSpan Short = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan Long = TimeSpan.FromSeconds(20);

    private readonly List<IAsyncDisposable> _disposables = new();
    private readonly List<string> _dirs = new();
    private readonly X509Certificate2 _oldCert = RotationServer.NewCert("CN=old-server");
    private readonly X509Certificate2 _nextCert = RotationServer.NewCert("CN=next-server");
    private readonly X509Certificate2 _strangerCert = RotationServer.NewCert("CN=stranger");
    private readonly X509Certificate2 _agentCert = RotationServer.NewCert("CN=agent");

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (var disposable in _disposables)
            await disposable.DisposeAsync();

        foreach (var dir in _dirs)
            try { Directory.Delete(dir, true); } catch { }
    }

    // ── Non-breaking: an agent that never rotated behaves exactly as before ──────────────────────────────

    [Fact]
    public async Task SingleThumbprint_PinsTheConfiguredOne_AndWorks()
    {
        var server = StartServer(_oldCert);
        var host = StartPollingAgent(server, _oldCert.Thumbprint, new ServerTrustSet(null));

        (await server.CallPollingAgent("sub-1", _agentCert.Thumbprint, Long)).ShouldBe(ProcessState.Running);
        host.PollPins.ShouldBe(new[] { _oldCert.Thumbprint });
    }

    [Fact]
    public async Task SingleThumbprint_ServerSwitchesCertificate_StaysRejected_AsBeforeRotationExisted()
    {
        var server = StartServer(_oldCert);
        var host = StartPollingAgent(server, _oldCert.Thumbprint, new ServerTrustSet(null));
        await server.CallPollingAgent("sub-1", _agentCert.Thumbprint, Long);

        await server.Restart(_nextCert);
        await host.RepinTargetsAsync(CancellationToken.None);

        await Should.ThrowAsync<Exception>(() => server.CallPollingAgent("sub-1", _agentCert.Thumbprint, Short), "an agent that was never told about the next certificate must not trust it");
        host.PollPins.ShouldBe(new[] { _oldCert.Thumbprint });
    }

    // ── Rotation: the agent trusts a set and follows the server ──────────────────────────────────────────

    [Fact]
    public async Task TwoThumbprintsTrusted_ServerSwitches_AgentFollowsWithoutRestart()
    {
        var server = StartServer(_oldCert);
        var host = StartPollingAgent(server, _oldCert.Thumbprint, TrustWithAnnounced(_nextCert.Thumbprint));
        await server.CallPollingAgent("sub-1", _agentCert.Thumbprint, Long);
        host.PollPins.ShouldBe(new[] { _oldCert.Thumbprint }, "while the server still presents the old certificate the pin stays on it");

        await server.Restart(_nextCert);

        (await server.CallPollingAgent("sub-1", _agentCert.Thumbprint, Long)).ShouldBe(ProcessState.Running);
        host.PollPins.ShouldBe(new[] { _nextCert.Thumbprint }, "the agent re-pinned to the certificate the server now presents");
    }

    [Fact]
    public async Task TwoThumbprintsTrusted_StartingAgainstANewServer_PinsWhatTheServerPresents()
    {
        var server = StartServer(_nextCert);
        var host = StartPollingAgent(server, _oldCert.Thumbprint, TrustWithAnnounced(_nextCert.Thumbprint), followEvery: TimeSpan.FromHours(1));

        (await server.CallPollingAgent("sub-1", _agentCert.Thumbprint, Long)).ShouldBe(ProcessState.Running);
        host.PollPins.ShouldBe(new[] { _nextCert.Thumbprint }, "the initial pin alone (the follower is effectively off) must already be the presented certificate");
    }

    [Fact]
    public async Task UnknownServerCertificate_IsNeverTrusted_AndNeverPinned()
    {
        var server = StartServer(_oldCert);
        var host = StartPollingAgent(server, _oldCert.Thumbprint, TrustWithAnnounced(_nextCert.Thumbprint));
        await server.CallPollingAgent("sub-1", _agentCert.Thumbprint, Long);

        await server.Restart(_strangerCert);
        await host.RepinTargetsAsync(CancellationToken.None);

        await Should.ThrowAsync<Exception>(() => server.CallPollingAgent("sub-1", _agentCert.Thumbprint, Short), "a certificate the agent was never told about must not be able to serve it");
        host.PollPins.ShouldNotContain(_strangerCert.Thumbprint);
        host.PollPins.ShouldBe(new[] { _oldCert.Thumbprint });
    }

    [Fact]
    public async Task ReloadTrustList_RebuildsThePollingExpectation()
    {
        var server = StartServer(_oldCert);
        var host = StartPollingAgent(server, _oldCert.Thumbprint, new ServerTrustSet(null));
        await server.CallPollingAgent("sub-1", _agentCert.Thumbprint, Long);

        await server.Restart(_nextCert);
        host.ReloadTrustList(_nextCert.Thumbprint);

        host.PollPins.ShouldBe(new[] { _nextCert.Thumbprint }, "reload used to change only the inbound trust list; the polling pin must move with it");
        (await server.CallPollingAgent("sub-1", _agentCert.Thumbprint, Long)).ShouldBe(ProcessState.Running);
    }

    [Fact]
    public async Task ReloadTrustList_KeepsTheAnnouncedThumbprints()
    {
        var server = StartServer(_oldCert);
        var host = StartPollingAgent(server, _oldCert.Thumbprint, TrustWithAnnounced(_nextCert.Thumbprint));

        host.ReloadTrustList(_oldCert.Thumbprint);

        host.IsTrusted(_nextCert.Thumbprint).ShouldBeTrue("a config reload must not forget what the server announced");
        host.IsTrusted(_oldCert.Thumbprint).ShouldBeTrue();
        await Task.CompletedTask;
    }

    // ── Persistence ──────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task AnnouncedThumbprint_SurvivesAnAgentRestart()
    {
        var dir = NewDir();
        new ServerTrustStore(dir).Save(new[] { _nextCert.Thumbprint });

        var server = StartServer(_nextCert);
        var host = StartPollingAgent(server, _oldCert.Thumbprint, new ServerTrustSet(new ServerTrustStore(dir)));

        (await server.CallPollingAgent("sub-1", _agentCert.Thumbprint, Long)).ShouldBe(ProcessState.Running);
        host.PollPins.ShouldBe(new[] { _nextCert.Thumbprint });
    }

    [Fact]
    public void CorruptTrustFile_FallsBackToTheConfiguredThumbprint()
    {
        var dir = NewDir();
        File.WriteAllText(Path.Combine(dir, ServerTrustStore.FileName), "{ not json");

        var trust = new ServerTrustSet(new ServerTrustStore(dir));

        trust.Announced.ShouldBeEmpty();
    }

    [Fact]
    public void StoredThumbprints_AreValidatedAndNormalised()
    {
        var dir = NewDir();
        File.WriteAllText(Path.Combine(dir, ServerTrustStore.FileName), $"{{\"announced\":[\"{_nextCert.Thumbprint.ToLowerInvariant()}\",\"not-a-thumbprint\",\"\"]}}");

        new ServerTrustStore(dir).Load().ShouldBe(new[] { _nextCert.Thumbprint });
    }

    // ── Listening agents: the server dials out with whichever certificate it holds ───────────────────────

    [Fact]
    public async Task ListeningAgent_TrustsTheAnnouncedCertificate_AndTheOldOne()
    {
        var host = StartListeningAgent(_oldCert.Thumbprint, TrustWithAnnounced(_nextCert.Thumbprint));

        await using var oldServer = new RotationServer(_oldCert);
        await using var nextServer = new RotationServer(_nextCert);

        (await oldServer.CallListeningAgent(host.ListeningPort, _agentCert.Thumbprint, Long)).ShouldBe(ProcessState.Running);
        (await nextServer.CallListeningAgent(host.ListeningPort, _agentCert.Thumbprint, Long)).ShouldBe(ProcessState.Running);
    }

    [Fact]
    public async Task ListeningAgent_RejectsAnUnknownServerCertificate()
    {
        var host = StartListeningAgent(_oldCert.Thumbprint, TrustWithAnnounced(_nextCert.Thumbprint));

        await using var stranger = new RotationServer(_strangerCert);

        await Should.ThrowAsync<Exception>(() => stranger.CallListeningAgent(host.ListeningPort, _agentCert.Thumbprint, Short));
    }

    [Fact]
    public async Task ListeningAgent_ReloadKeepsTheAnnouncedCertificateTrusted()
    {
        var host = StartListeningAgent(_oldCert.Thumbprint, TrustWithAnnounced(_nextCert.Thumbprint));

        host.ReloadTrustList(_oldCert.Thumbprint);

        await using var nextServer = new RotationServer(_nextCert);

        (await nextServer.CallListeningAgent(host.ListeningPort, _agentCert.Thumbprint, Long)).ShouldBe(ProcessState.Running);
    }

    // ── Pure pin selection ───────────────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("B", "A", "A,B", "B")]       // the server presents a trusted one: follow it
    [InlineData("b", "A", "A,B", "B")]       // case-insensitive, the trusted spelling wins
    [InlineData("C", "A", "A,B", "A")]       // unknown presented: keep the current pin
    [InlineData(null, "A", "A,B", "A")]      // probe failed: keep the current pin
    [InlineData("C", "X", "A,B", "A")]       // current pin no longer trusted: fall back to the first trusted
    [InlineData(null, null, "A,B", "A")]
    public void SelectPin_NeverReturnsAThumbprintOutsideTheTrustedSet(string presented, string current, string trusted, string expected)
    {
        ServerCertificateProbe.SelectPin(presented, current, trusted.Split(',')).ShouldBe(expected);
    }

    // ── Helpers ──────────────────────────────────────────────────────────────────────────────────────────

    private RotationServer StartServer(X509Certificate2 cert)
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
        var host = new TentacleHalibutHost(_agentCert, script, settings, new CapabilitiesService(metadata: null), serverTrust: trust);

        _disposables.Add(host);

        return host;
    }

    private ServerTrustSet TrustWithAnnounced(string announced)
    {
        var dir = NewDir();

        new ServerTrustStore(dir).Save(new[] { announced });

        return new ServerTrustSet(new ServerTrustStore(dir));
    }

    private string NewDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"squid-trust-{Guid.NewGuid():N}");

        Directory.CreateDirectory(dir);
        _dirs.Add(dir);

        return dir;
    }
}
