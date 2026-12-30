using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Autofac;
using Halibut;
using Microsoft.Extensions.Configuration;
using Serilog;
using Shouldly;
using Squid.Core.Halibut;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Settings.Halibut;
using Squid.Core.Settings.SelfCert;
using Squid.E2ETests.Infrastructure;

namespace Squid.E2ETests.Deployments.Kubernetes.Agent;

public class KubernetesAgentE2EFixture<TTestClass> : E2EFixtureBase<TTestClass>
{
    public TentacleStub Stub { get; private set; }
    public CapturingLogSink LogSink { get; } = new();

    private int _pollingPort;
    protected override void RegisterOverrides(ContainerBuilder builder, IConfiguration configuration)
    {
        _pollingPort = GetAvailablePort();

        builder.RegisterInstance(new HalibutSetting
        {
            Polling = new PollingSettings { Enabled = true, Port = _pollingPort }
        }).AsSelf().SingleInstance();
    }

    protected override async Task OnInitializedAsync()
    {
        // Register this fixture's sink with the process-wide multiplex sink (see
        // MultiplexCapturingSink). Don't re-assign Log.Logger — concurrent fixtures
        // would race on the static and lose log events.
        MultiplexCapturingSink.Instance.Register(LogSink);

        var serverThumbprint = GetServerThumbprint();

        await WaitForTheFirstTrustListAsync().ConfigureAwait(false);

        Stub = TentacleStub.CreatePolling(serverThumbprint, _pollingPort, KindClusterFixture.DefaultKubeconfigPath);

        var halibutRuntime = LifetimeScope.Resolve<HalibutRuntime>();
        halibutRuntime.Trust(Stub.Thumbprint);

        await StoreTheAgentAsync().ConfigureAwait(false);

        halibutRuntime.IsTrusted(Stub.Thumbprint).ShouldBeTrue("the server read its list of agents again and dropped this one, so it would cut the agent off in the middle of a test");
    }

    // The server reads the agents it trusts from the database right after it starts, and again every few seconds. Each time it cuts off everyone who is not in there.
    private async Task WaitForTheFirstTrustListAsync()
    {
        var trust = LifetimeScope.Resolve<IPollingTrustDistributor>();
        var deadline = DateTime.UtcNow.AddSeconds(60);

        while (!trust.InitialLoadCompleted)
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("The server did not read its list of trusted agents within 60 seconds; look for 'Halibut trust reconfigured' or 'Halibut initial trust load failed' in the log.");

            await Task.Delay(50).ConfigureAwait(false);
        }
    }

    // Without environment or role no deployment picks this machine: each test adds the one it deploys to.
    private async Task StoreTheAgentAsync()
    {
        var endpoint = JsonSerializer.Serialize(new { CommunicationStyle = "KubernetesAgent", Stub.SubscriptionId, Stub.Thumbprint });
        var machine = new Machine { Name = $"fixture-agent-{Stub.SubscriptionId}", Slug = $"fixture-agent-{Stub.SubscriptionId}", Roles = string.Empty, EnvironmentIds = string.Empty, Endpoint = endpoint, SpaceId = 1 };

        await Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            await repository.InsertAsync(machine).ConfigureAwait(false);
            await unitOfWork.SaveChangesAsync().ConfigureAwait(false);
        }).ConfigureAwait(false);

        await LifetimeScope.Resolve<IPollingTrustDistributor>().ReconfigureAsync().ConfigureAwait(false);
    }

    protected override async Task OnDisposingAsync()
    {
        MultiplexCapturingSink.Instance.Unregister(LogSink);

        if (Stub != null)
            await Stub.DisposeAsync().ConfigureAwait(false);
    }

    private string GetServerThumbprint()
    {
        var selfCertSetting = LifetimeScope.Resolve<SelfCertSetting>();
        var certBytes = Convert.FromBase64String(selfCertSetting.Base64);

        using var cert = X509CertificateLoader.LoadPkcs12(certBytes, selfCertSetting.Password);

        return cert.Thumbprint;
    }

    private static int GetAvailablePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();

        return port;
    }
}
