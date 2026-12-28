using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Halibut;
using Halibut.Diagnostics;
using Squid.Message.Constants;
using Squid.Message.Contracts.Tentacle;
using Squid.Message.Contracts.Tentacle.V2;
using Squid.Tentacle.Configuration;
using Squid.Tentacle.Core;
using Squid.Tentacle.Halibut;
using Squid.Tentacle.ScriptExecution;
using Squid.Tentacle.ScriptExecution.State;
using Squid.Tentacle.ScriptExecution.V2;
using Squid.Tentacle.Tests.Support;

namespace Squid.Tentacle.Tests.Halibut;

/// <summary>
/// Fidelity tier: HIGH: the real <see cref="TentacleHalibutHost"/>, polling or listening over mTLS on a real loopback port, around a real
/// <see cref="LocalScriptService"/> that runs real bash; the server is a real <see cref="HalibutRuntime"/>.
/// </summary>
[Trait("Category", TentacleTestCategories.Core)]
public sealed class TentacleHalibutHostStatusWaitTests : IAsyncLifetime
{
    private const int LongWait = 20_000;

    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

    // Far below LongWait, so a probe that waits for a held call is still found; far above what an answer takes on a busy machine.
    private static readonly TimeSpan ProbeLimit = TimeSpan.FromSeconds(10);

    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"squid-status-wait-{Guid.NewGuid():N}");
    private readonly string _subscription = $"wait-{Guid.NewGuid():N}";
    private readonly HalibutTimeoutsAndLimits _limits = HalibutTimeoutsAndLimits.RecommendedValues();
    private readonly List<ScriptTicket> _tickets = new();
    private X509Certificate2 _agentCert = null!;
    private X509Certificate2 _serverCert = null!;
    private LocalScriptService _backend = null!;
    private HalibutRuntime _server = null!;
    private TentacleHalibutHost _host = null!;
    private int _serverPort;

    public Task InitializeAsync()
    {
        _agentCert = NewCert("CN=wait-agent");
        _serverCert = NewCert("CN=wait-server");
        _backend = new LocalScriptService(new ScriptStateStoreFactory(), null, new ScriptTombstoneStore(_dir));
        _server = new HalibutRuntimeBuilder().WithServerCertificate(_serverCert).WithHalibutTimeoutsAndLimits(_limits).Build();
        _server.Trust(_agentCert.Thumbprint);
        _serverPort = _server.Listen(new IPEndPoint(IPAddress.Loopback, 0));

        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        foreach (var ticket in _tickets)
        {
            try { _backend.CancelScript(new CancelScriptCommandV2(ticket, 0)); } catch { }
            try { Directory.Delete(Path.Combine(Path.GetTempPath(), $"squid-tentacle-{ticket.TaskId}"), recursive: true); } catch { }
        }

        if (_host != null) await _host.DisposeAsync();

        await _server.DisposeAsync();

        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AHeldCall_AnswersWithTheLine_WhenItIsPrinted(bool polling)
    {
        if (OperatingSystem.IsWindows()) return;

        var client = Start(polling);
        var ticket = await RunAsync(client, "sleep 2; echo now; sleep 20");
        var asked = Stopwatch.GetTimestamp();

        var answer = await client.GetStatusAsync(Ask(ticket, 0, LongWait)).WaitAsync(Limit);

        answer.Logs.Select(l => l.Text).ShouldBe(new[] { "now" });
        answer.Waited.ShouldBeTrue();
        Stopwatch.GetElapsedTime(asked).ShouldBeLessThan(TimeSpan.FromSeconds(8), "the line came after 2 s, the wait was 20 s");
    }

    [Fact]
    public async Task AHeldCall_AnswersWhenTheScriptEnds()
    {
        if (OperatingSystem.IsWindows()) return;

        var client = Start(polling: true);
        var ticket = await RunAsync(client, "sleep 2; exit 3");

        var answer = await client.GetStatusAsync(Ask(ticket, 0, LongWait)).WaitAsync(TimeSpan.FromSeconds(10));

        answer.State.ShouldBe(ScriptStateV2.Completed);
        answer.ExitCode.ShouldBe(3);
    }

    [Fact]
    public async Task ASilentScript_IsAnsweredWhenTheWaitIsOver_FromTheSameLine()
    {
        if (OperatingSystem.IsWindows()) return;

        var client = Start(polling: true);
        var ticket = await RunAsync(client, "sleep 30");

        var answer = await client.GetStatusAsync(Ask(ticket, 0, 500)).WaitAsync(Limit);

        answer.State.ShouldBe(ScriptStateV2.Running);
        answer.Waited.ShouldBeTrue();
        answer.NextLogSequence.ShouldBe(0);
    }

    [Fact]
    public async Task ACancel_NeverQueuesBehindHeldCalls_AndEndsThem()
    {
        if (OperatingSystem.IsWindows()) return;

        var client = Start(polling: true, connections: 3);
        var ticket = await RunAsync(client, "sleep 30");

        // More held calls than the agent has connections: all but one must come back at once, or the cancel would have no way in.
        var calls = Enumerable.Range(0, 5).Select(_ => client.GetStatusAsync(Ask(ticket, 0, LongWait))).ToList();
        await Task.Delay(TimeSpan.FromSeconds(2));
        var held = calls.Where(c => !c.IsCompleted).ToList();
        var asked = Stopwatch.GetTimestamp();
        await client.CancelScriptAsync(new CancelScriptCommandV2(ticket, 0)).WaitAsync(Limit);

        held.Count.ShouldBe(1);
        Stopwatch.GetElapsedTime(asked).ShouldBeLessThan(TimeSpan.FromSeconds(7), "a cancel that waits for a held call takes the rest of its 20 s");
        var ended = await held[0].WaitAsync(TimeSpan.FromSeconds(7));
        ended.State.ShouldBe(ScriptStateV2.Completed);
        ended.ExitCode.ShouldBe(ScriptExitCodes.Canceled);
        (await Task.WhenAll(calls.Except(held))).ShouldAllBe(answer => !answer.Waited);
    }

    // A probe that has to wait for a held call takes up to its 20 s; the server gives it 3. Six silent scripts ask for more held calls than the agent has connections, two more print a lot, and none of that may keep a probe out.
    [Fact]
    public async Task AProbe_IsAnsweredInTime_WhileSeveralBusyScriptsAreWatched()
    {
        if (OperatingSystem.IsWindows()) return;

        var client = Start(polling: true);
        var capabilities = _server.CreateAsyncClient<ICapabilitiesService, IAsyncCapabilitiesService>(new ServiceEndPoint(new Uri($"poll://{_subscription}/"), _agentCert.Thumbprint, _limits));
        using var watching = new CancellationTokenSource();
        var watched = new List<Task>();

        for (var i = 0; i < 8; i++)
        {
            var ticket = await RunAsync(client, i < 6 ? "sleep 60" : "for i in $(seq 1 100000); do echo line $i; done; sleep 60");
            watched.Add(Task.Run(async () => { while (!watching.IsCancellationRequested) await client.GetStatusAsync(Ask(ticket, 0, LongWait)); }));
        }

        for (var i = 0; i < 5; i++)
        {
            await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => capabilities.GetCapabilitiesAsync(CapabilitiesRequest.AnsweredByTheAgent()))).WaitAsync(ProbeLimit);
            await Task.Delay(500);
        }

        watching.Cancel();
        _tickets.ForEach(ticket => _backend.CancelScript(new CancelScriptCommandV2(ticket, 0)));
        await Task.WhenAll(watched).WaitAsync(Limit);
    }

    [Fact]
    public async Task AServerThatDoesNotAsk_IsAnsweredAtOnce()
    {
        if (OperatingSystem.IsWindows()) return;

        var client = Start(polling: true);
        var ticket = await RunAsync(client, "sleep 30");

        var answer = await client.GetStatusAsync(new ScriptStatusRequestV2(ticket, 0)).WaitAsync(TimeSpan.FromSeconds(5));

        answer.State.ShouldBe(ScriptStateV2.Running);
        answer.Waited.ShouldBeFalse();
    }

    private IAsyncScriptServiceV2 Start(bool polling, int connections = 5)
    {
        var settings = new TentacleSettings { ServerCommsUrl = $"https://localhost:{_serverPort}/", PollingConnectionCount = connections };
        _host = new TentacleHalibutHost(_agentCert, TentacleApp.BuildScriptService(_backend), settings);

        if (polling) _host.StartPolling(_serverCert.Thumbprint, _subscription);
        else _host.StartListening(0, _serverCert.Thumbprint);

        var uri = polling ? new Uri($"poll://{_subscription}/") : new Uri($"https://localhost:{_host.ListeningPort}/");

        return _server.CreateAsyncClient<IScriptServiceV2, IAsyncScriptServiceV2>(new ServiceEndPoint(uri, _agentCert.Thumbprint, _limits));
    }

    private async Task<ScriptTicket> RunAsync(IAsyncScriptServiceV2 client, string script)
    {
        var ticket = new ScriptTicket(Guid.NewGuid().ToString("N"));
        _tickets.Add(ticket);
        await client.StartScriptAsync(new StartScriptCommandV2 { ScriptTicket = ticket, ScriptBody = script, Isolation = ScriptIsolationLevel.NoIsolation }).WaitAsync(Limit);

        return ticket;
    }

    private static ScriptStatusRequestV2 Ask(ScriptTicket ticket, long after, int wait) => new(ticket, after) { WaitMilliseconds = wait };

    private static X509Certificate2 NewCert(string subject)
    {
        using var rsa = RSA.Create(2048);
        using var cert = new CertificateRequest(subject, rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1).CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1));

        return X509CertificateLoader.LoadPkcs12(cert.Export(X509ContentType.Pfx), null);
    }
}
