using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Halibut;
using Halibut.Diagnostics;
using Halibut.ServiceModel;
using Microsoft.Extensions.Configuration;
using Squid.Message.Contracts.Tentacle;
using Squid.Message.Contracts.Tentacle.V2;
using Squid.Tentacle.Abstractions;
using Squid.Tentacle.Configuration;
using Squid.Tentacle.Core;
using Squid.Tentacle.Flavors.Tentacle;

namespace Squid.E2ETests.Infrastructure;

public partial class TentacleStub : IAsyncDisposable
{
    public string Thumbprint { get; }
    public string SubscriptionId { get; }
    public int? ListeningPort { get; }

    /// <summary>How often this agent itself was asked what it can do and how its upgrade goes.</summary>
    public int CapabilitiesCalls => _capabilities.Calls;

    /// <summary>What this agent says of its latest upgrade from now on, as a real one reads it from its files on every call.</summary>
    public void ReportUpgrade(string statusJson, string eventLines, string log) => _capabilities.Upgrade = new() { [CapabilitiesService.UpgradeStatusMetadataKey] = statusJson, [CapabilitiesService.UpgradeEventsMetadataKey] = eventLines, [CapabilitiesService.UpgradeLogMetadataKey] = log };

    private readonly HalibutRuntime _agentRuntime;
    private AsyncCapabilitiesServiceAdapter _capabilities;

    /// <summary>What the agent program gives its answer on top of what it finds out about the computer: without it the server met an agent here that no installation has.</summary>
    private static Dictionary<string, string> WhatAnInstalledAgentAdds() => new TentacleFlavor().CreateRuntime(new TentacleFlavorContext { TentacleSettings = new TentacleSettings(), Configuration = new ConfigurationBuilder().Build() }).Metadata;

    /// <summary>Creates a Polling-mode TentacleStub that connects outbound to the Server's polling listener.</summary>
    public static TentacleStub CreatePolling(string serverThumbprint, int serverPollingPort, string kubeconfigPath = null,
        IScriptService service = null, IScriptServiceV2 scriptServiceV2 = null,
        Func<ScriptTicket, Task> beforeStart = null, Action<bool> afterStart = null, string reportedOs = null)
        => new(serverThumbprint, serverPollingPort, kubeconfigPath, service, scriptServiceV2, beforeStart, afterStart, reportedOs);

    /// <summary>Creates a Listening-mode TentacleStub that accepts inbound connections from the Server.</summary>
    public static TentacleStub CreateListening(int listeningPort, string kubeconfigPath = null,
        IScriptService service = null, Func<ScriptTicket, Task> beforeStart = null, Action<bool> afterStart = null,
        string reportedOs = null, IScriptServiceV2 scriptServiceV2 = null)
        => new(listeningPort, kubeconfigPath, service, scriptServiceV2, beforeStart, afterStart, reportedOs);

    // Polling mode constructor
    private TentacleStub(string serverThumbprint, int serverPollingPort, string kubeconfigPath,
        IScriptService service, IScriptServiceV2 scriptServiceV2,
        Func<ScriptTicket, Task> beforeStart, Action<bool> afterStart, string reportedOs)
    {
        SubscriptionId = Guid.NewGuid().ToString("N");

        var agentCert = CreateSelfSignedCert();
        Thumbprint = agentCert.Thumbprint;

        _agentRuntime = BuildRuntime(agentCert, kubeconfigPath, service, scriptServiceV2, beforeStart, afterStart, reportedOs);
        _agentRuntime.Trust(serverThumbprint);

        var timeouts = HalibutTimeoutsAndLimits.RecommendedValues();

        _agentRuntime.Poll(
            new Uri($"poll://{SubscriptionId}/"),
            new ServiceEndPoint(
                new Uri($"https://localhost:{serverPollingPort}/"),
                serverThumbprint,
                timeouts),
            CancellationToken.None);
    }

    // Listening mode constructor
    private TentacleStub(int listeningPort, string kubeconfigPath, IScriptService service, IScriptServiceV2 scriptServiceV2,
        Func<ScriptTicket, Task> beforeStart, Action<bool> afterStart, string reportedOs)
    {
        SubscriptionId = Guid.NewGuid().ToString("N");
        ListeningPort = listeningPort;

        var agentCert = CreateSelfSignedCert();
        Thumbprint = agentCert.Thumbprint;

        _agentRuntime = BuildRuntime(agentCert, kubeconfigPath, service, scriptServiceV2, beforeStart, afterStart, reportedOs);
        _agentRuntime.Listen(listeningPort);
    }

    /// <summary>Trust a Server certificate (required for Listening mode so the TLS handshake succeeds).</summary>
    public void Trust(string serverThumbprint)
    {
        _agentRuntime.Trust(serverThumbprint);
    }

    public async ValueTask DisposeAsync()
    {
        await _agentRuntime.DisposeAsync().ConfigureAwait(false);
    }

    private HalibutRuntime BuildRuntime(X509Certificate2 agentCert, string kubeconfigPath,
        IScriptService service = null, IScriptServiceV2 scriptServiceV2 = null,
        Func<ScriptTicket, Task> beforeStart = null, Action<bool> afterStart = null,
        string reportedOs = null)
    {
        service ??= new ScriptRunner(kubeconfigPath);
        var v2 = scriptServiceV2 ?? service as IScriptServiceV2;
        var asyncAdapter = new AsyncScriptServiceAdapter(service, beforeStart, afterStart);

        var metadata = WhatAnInstalledAgentAdds();
        if (reportedOs != null) metadata[RuntimeCapabilitiesInspector.MetaOs] = reportedOs;

        var capsService = new CapabilitiesService(metadata, advertiseScriptServiceV2: v2 != null);
        _capabilities = new AsyncCapabilitiesServiceAdapter(capsService);

        var serviceFactory = new DelegateServiceFactory();
        serviceFactory.Register<IScriptService, IScriptServiceAsync>(() => asyncAdapter);
        if (v2 != null)
            serviceFactory.Register<IScriptServiceV2, IScriptServiceV2Async>(() => new AsyncScriptServiceV2Adapter(v2, beforeStart, afterStart));
        serviceFactory.Register<ICapabilitiesService, ICapabilitiesServiceAsync>(() => _capabilities);

        return new HalibutRuntimeBuilder()
            .WithServiceFactory(serviceFactory)
            .WithServerCertificate(agentCert)
            .WithHalibutTimeoutsAndLimits(HalibutTimeoutsAndLimits.RecommendedValues())
            .Build();
    }

    private static X509Certificate2 CreateSelfSignedCert()
    {
        using var rsa = RSA.Create(2048);

        var request = new CertificateRequest(
            "CN=tentacle-stub-e2e",
            rsa,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);

        using var cert = request.CreateSelfSigned(
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow.AddYears(1));

        return X509CertificateLoader.LoadPkcs12(
            cert.Export(X509ContentType.Pfx, string.Empty),
            string.Empty,
            X509KeyStorageFlags.Exportable);
    }

    private sealed class AsyncCapabilitiesServiceAdapter : ICapabilitiesServiceAsync
    {
        private readonly ICapabilitiesService _inner;
        private int _calls;

        public AsyncCapabilitiesServiceAdapter(ICapabilitiesService inner) => _inner = inner;

        public int Calls => Volatile.Read(ref _calls);

        public Dictionary<string, string> Upgrade { get; set; } = new();

        public Task<CapabilitiesResponse> GetCapabilitiesAsync(CapabilitiesRequest request, CancellationToken ct)
        {
            Interlocked.Increment(ref _calls);

            var response = _inner.GetCapabilities(request);

            foreach (var (key, value) in Upgrade) response.Metadata[key] = value;

            return Task.FromResult(response);
        }
    }

    private sealed class AsyncScriptServiceAdapter(IScriptService inner, Func<ScriptTicket, Task> beforeStart, Action<bool> afterStart) : IScriptServiceAsync
    {
        public async Task<ScriptStatusResponse> StartScriptAsync(StartScriptCommand command, CancellationToken ct)
        {
            if (beforeStart != null) await beforeStart(command.ScriptTicket);
            var response = inner.StartScript(command);
            afterStart?.Invoke(response.StopConfirmed);
            return response;
        }

        public Task<ScriptStatusResponse> StartScriptWithFenceAsync(StartScriptCommand command, string epoch, CancellationToken ct)
            => epoch == Squid.Tentacle.ScriptExecution.V2.ScriptTombstoneStore.StopFenceEpoch
                ? StartScriptAsync(command, ct)
                : throw new InvalidOperationException("Agent changed before script dispatch.");

        public Task<ScriptStatusResponse> GetStatusAsync(ScriptStatusRequest request, CancellationToken ct)
            => Task.FromResult(inner.GetStatus(request));

        public Task<ScriptStatusResponse> CompleteScriptAsync(CompleteScriptCommand command, CancellationToken ct)
            => Task.FromResult(inner.CompleteScript(command));

        public Task<ScriptStatusResponse> CancelScriptAsync(CancelScriptCommand command, CancellationToken ct)
            => Task.FromResult(inner.CancelScript(command));
    }

    private sealed class AsyncScriptServiceV2Adapter(IScriptServiceV2 inner, Func<ScriptTicket, Task> beforeStart, Action<bool> afterStart) : IScriptServiceV2Async
    {
        public async Task<ScriptStatusResponseV2> StartScriptAsync(StartScriptCommandV2 command, CancellationToken ct)
        {
            if (beforeStart != null) await beforeStart(command.ScriptTicket);
            var response = inner.StartScript(command);
            afterStart?.Invoke(response.StopConfirmed);
            return response;
        }

        public Task<ScriptStatusResponseV2> StartScriptWithFenceAsync(StartScriptCommandV2 command, string epoch, CancellationToken ct)
            => epoch == Squid.Tentacle.ScriptExecution.V2.ScriptTombstoneStore.StopFenceEpoch
                ? StartScriptAsync(command, ct)
                : throw new InvalidOperationException("Agent changed before script dispatch.");

        public Task<ScriptStatusResponseV2> GetStatusAsync(ScriptStatusRequestV2 request, CancellationToken ct)
            => Task.FromResult(inner.GetStatus(request));

        public Task<ScriptStatusResponseV2> CancelScriptAsync(CancelScriptCommandV2 command, CancellationToken ct)
            => Task.FromResult(inner.CancelScript(command));

        public Task<CompleteScriptResponseV2> CompleteScriptAsync(CompleteScriptCommandV2 command, CancellationToken ct)
            => Task.FromResult(inner.CompleteScript(command));
    }
}
