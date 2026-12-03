using Halibut;
using Halibut.Diagnostics;
using Halibut.ServiceModel;
using Serilog;
using Squid.Message.Contracts.Tentacle;
using Squid.Tentacle.Certificate;

namespace Squid.Tentacle.Halibut;

// Server-certificate rotation on the polling path: Halibut's ServiceEndPoint pins exactly ONE server thumbprint, so the
// agent chooses which of the thumbprints it trusts to pin for each server URL, and re-chooses when the server switches.
public partial class TentacleHalibutHost
{
    private readonly ServerTrustSet _trust;
    private readonly object _pollGate = new();
    private readonly List<PollTarget> _pollTargets = new();
    private Uri _pollUri;
    private ProxyDetails _halibutProxy;
    private int _connectionCount;

    /// <summary>How often a polling agent that trusts more than one server thumbprint re-checks which one the server presents.</summary>
    internal TimeSpan PinRecheckInterval { get; set; } = TimeSpan.FromSeconds(30);

    internal TimeSpan ProbeTimeout { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>The thumbprint each polling server URL is currently pinned to (diagnostics and tests).</summary>
    internal IReadOnlyList<string> PollPins { get { lock (_pollGate) return _pollTargets.Select(t => t.Pin).ToList(); } }

    /// <summary>Whether the inbound Halibut trust list holds <paramref name="thumbprint"/> (diagnostics and tests).</summary>
    internal bool IsTrusted(string thumbprint) => _runtime.IsTrusted(thumbprint);

    /// <summary>
    /// Applies what the server announced over the channel the agent already trusts: widens (or, for a retired thumbprint,
    /// narrows) the Halibut trust list, persists it, and lets the polling pins follow. Never throws to the caller.
    /// </summary>
    internal ServerCertificateAnnouncementResponse ApplyAnnouncement(ServerCertificateAnnouncement announcement)
    {
        var changed = announcement != null && _trust.Apply(announcement.Current, announcement.Next, announcement.Retired);

        if (changed) ApplyTrustChange();

        return new ServerCertificateAnnouncementResponse { TrustedThumbprints = _trust.Effective.ToList(), Changed = changed };
    }

    private void ApplyTrustChange()
    {
        var effective = _trust.Effective;

        if (effective.Count > 0) _runtime.TrustOnly(effective);

        Log.Information("Server announced its certificates; this agent now trusts {Count} server thumbprint(s)", effective.Count);

        _ = Task.Run(() => RepinTargetsAsync(_pollCts.Token));
    }

    private int StartPollTarget(Uri url, string configuredPin)
    {
        var pin = ChooseInitialPin(url, configuredPin);
        var target = new PollTarget(url, pin);

        lock (_pollGate)
        {
            _pollTargets.Add(target);

            return StartPolls(target);
        }
    }

    // One thumbprint trusted (every install that has never rotated): no choice to make, no network probe — the pin is exactly what it always was.
    private string ChooseInitialPin(Uri url, string configuredPin)
    {
        var trusted = _trust.Effective;

        if (trusted.Count < 2 || _halibutProxy != null) return configuredPin;

        var presented = ServerCertificateProbe.TryGetThumbprintAsync(url, ProbeTimeout, _pollCts.Token).GetAwaiter().GetResult();

        return ServerCertificateProbe.SelectPin(presented, configuredPin, trusted);
    }

    // Caller holds _pollGate.
    private int StartPolls(PollTarget target)
    {
        target.Cts = CancellationTokenSource.CreateLinkedTokenSource(_pollCts.Token);

        var endpoint = new ServiceEndPoint(target.Url, target.Pin, _halibutProxy, HalibutTimeoutsAndLimits.RecommendedValues());

        for (var i = 0; i < _connectionCount; i++)
            _runtime.Poll(_pollUri, endpoint, target.Cts.Token);

        return _connectionCount;
    }

    private void StartPinFollower()
    {
        if (_halibutProxy != null)
            Log.Information("Polling goes through a proxy, so the agent cannot check which server certificate is presented; it stays pinned to its configured server thumbprint and does not advertise server-certificate rotation, so the server reports it as unsupported and will not promote a new certificate until it is moved off the proxy or re-registered");

        _ = Task.Run(() => FollowServerCertificateAsync(_pollCts.Token));
    }

    private async Task FollowServerCertificateAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(PinRecheckInterval, ct).ConfigureAwait(false);

                await RepinTargetsAsync(ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Polling was cancelled (drain / dispose).
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Server certificate follower stopped unexpectedly; polling stays pinned to its current server thumbprint");
        }
    }

    private void RepinTargets() => RepinTargetsAsync(_pollCts.Token).GetAwaiter().GetResult();

    internal async Task RepinTargetsAsync(CancellationToken ct)
    {
        foreach (var target in SnapshotTargets())
            await RepinAsync(target, ct).ConfigureAwait(false);
    }

    private List<PollTarget> SnapshotTargets()
    {
        lock (_pollGate)
            return _pollTargets.ToList();
    }

    private async Task RepinAsync(PollTarget target, CancellationToken ct)
    {
        var trusted = _trust.Effective;

        if (trusted.Count == 0) return;

        var presented = await ProbeIfChoiceExistsAsync(target, trusted, ct).ConfigureAwait(false);
        var pin = ServerCertificateProbe.SelectPin(presented, target.Pin, trusted);

        if (string.Equals(pin, target.Pin, StringComparison.OrdinalIgnoreCase)) return;

        RestartPolls(target, pin);
    }

    // Probing is only worth a handshake when there is something to choose between, and impossible through a proxy.
    private async Task<string> ProbeIfChoiceExistsAsync(PollTarget target, IReadOnlyList<string> trusted, CancellationToken ct)
    {
        if (trusted.Count < 2 || _halibutProxy != null) return null;

        return await ServerCertificateProbe.TryGetThumbprintAsync(target.Url, ProbeTimeout, ct).ConfigureAwait(false);
    }

    private void RestartPolls(PollTarget target, string pin)
    {
        lock (_pollGate)
        {
            if (_pollCts.IsCancellationRequested) return;

            Log.Information("Polling {ServerUrl} is re-pinned from server thumbprint {OldThumbprint} to {NewThumbprint}", target.Url, target.Pin, pin);

            target.Cts.Cancel();
            target.Cts.Dispose();
            target.Pin = pin;

            StartPolls(target);
        }
    }

    // Halibut routes by interface name, so this sits beside the other services on every agent; an old server never calls it.
    private void RegisterServerCertificateService(DelegateServiceFactory serviceFactory)
    {
        var adapter = new AsyncServerCertificateServiceAdapter(this);

        serviceFactory.Register<IServerCertificateService, IServerCertificateServiceAsync>(() => adapter);
    }

    private sealed class AsyncServerCertificateServiceAdapter : IServerCertificateServiceAsync
    {
        private readonly TentacleHalibutHost _host;

        public AsyncServerCertificateServiceAdapter(TentacleHalibutHost host) => _host = host;

        public Task<ServerCertificateAnnouncementResponse> AnnounceAsync(ServerCertificateAnnouncement announcement, CancellationToken ct)
            => Task.FromResult(_host.ApplyAnnouncement(announcement));
    }

    private void DisposePollTargets()
    {
        lock (_pollGate)
        {
            foreach (var target in _pollTargets)
                target.Cts?.Dispose();

            _pollTargets.Clear();
        }
    }

    private sealed class PollTarget
    {
        public PollTarget(Uri url, string pin)
        {
            Url = url;
            Pin = pin;
        }

        public Uri Url { get; }

        public string Pin { get; set; }

        public CancellationTokenSource Cts { get; set; }
    }
}
