using Shouldly;
using System.Text.Json;
using Squid.Core.Services.DeploymentExecution.Kubernetes;
using Squid.Core.Services.Deployments.Account;
using Squid.Core.Services.Machines;
using Squid.Core.Services.Machines.Connectivity;
using Squid.E2ETests.Infrastructure;
using Squid.Message.Commands.Deployments.Account;
using Squid.Message.Commands.Machine;
using Squid.Message.Enums;
using Squid.Message.Models.Connectivity;
using Squid.Message.Models.Deployments.Account;
using Squid.Message.Models.Deployments.Machine;
using Xunit;

namespace Squid.E2ETests.Deployments.Kubernetes.Api;

/// <summary>
/// Fidelity: HIGH. "Test connection" of an unsaved Kubernetes API target against the real Kind cluster: the real tester,
/// validator, transport, KubernetesApi health check and kubectl. A real service-account token connects; a wrong one is
/// refused by the API server and explained by the shared KubernetesConnectionFailureClassifier. Nothing is saved either way.
/// </summary>
[Collection("KindCluster")]
[Trait("Category", "E2E")]
public class KubernetesApiTestConnectionE2ETests : KubernetesApiE2ETestBase, IClassFixture<E2EFixtureBase<KubernetesApiTestConnectionE2ETests>>
{
    private const int SpaceId = 1;

    private readonly E2EFixtureBase<KubernetesApiTestConnectionE2ETests> _fixture;

    public KubernetesApiTestConnectionE2ETests(KindClusterFixture cluster, E2EFixtureBase<KubernetesApiTestConnectionE2ETests> fixture) : base(cluster)
    {
        _fixture = fixture;
    }

    private Task<int> CreateTokenAccountAsync(string token) => _fixture.Run<IDeploymentAccountService, int>(async service => (await service.CreateAsync(new CreateDeploymentAccountCommand
    {
        SpaceId = SpaceId, Name = $"kind-token-{Guid.NewGuid():N}", AccountType = AccountType.Token, Credentials = JsonSerializer.SerializeToElement(new TokenCredentials { Token = token })
    }, CancellationToken.None)).DeploymentAccount.Id);

    // The tester the TestKubernetesApiConnectionCommand handler calls (the mediator route itself is covered by the integration tests).
    private async Task<ConnectionTestResult> TestDraftAsync(int accountId)
    {
        var command = new TestKubernetesApiConnectionCommand
        {
            SpaceId = SpaceId, ClusterUrl = await GetClusterUrlAsync(), SkipTlsVerification = true,
            ResourceReferences = new List<EndpointResourceReference> { new() { Type = EndpointResourceType.AuthenticationAccount, ResourceId = accountId } }
        };

        return await _fixture.Run<ITargetConnectionTester, ConnectionTestResult>(tester => tester.TestDraftKubernetesApiAsync(command, CancellationToken.None)).WaitAsync(TimeSpan.FromMinutes(3));
    }

    [Fact]
    public async Task DraftTarget_WithARealServiceAccountToken_Connects()
    {
        var accountId = await CreateTokenAccountAsync(await GetServiceAccountTokenAsync());

        var result = await TestDraftAsync(accountId);

        result.Successful.ShouldBeTrue($"a cluster-admin token must connect to the Kind cluster; output: {result.Output}");
        result.Cause.ShouldBe(TargetConnectionTester.ConnectedCause);
        result.Output.ShouldContain("Health check completed", Case.Sensitive, "kubectl get --raw /api must have been answered by the API server");
    }

    [Fact]
    public async Task DraftTarget_WithAWrongToken_IsExplainedAsUnauthorized()
    {
        var accountId = await CreateTokenAccountAsync("not-a-real-token");

        var result = await TestDraftAsync(accountId);

        result.Successful.ShouldBeFalse();
        result.Cause.ShouldBe(KubernetesConnectionFailureClassifier.Unauthorized, $"the shared classifier must explain the API server's refusal; output: {result.Output}");
    }

    // An edit form tests its unsaved change (here only the namespace) without re-sending the account: the saved target supplies it.
    [Fact]
    public async Task DraftOfASavedTarget_UsesWhatTheFormLeavesOut_AndConnects()
    {
        var accountId = await CreateTokenAccountAsync(await GetServiceAccountTokenAsync());
        var clusterUrl = await GetClusterUrlAsync();
        var machineId = await _fixture.Run<IMachineRegistrationService, int>(async service => (await service.RegisterKubernetesApiAsync(new RegisterKubernetesApiCommand
        {
            SpaceId = SpaceId, MachineName = $"kind-{Guid.NewGuid():N}", ClusterUrl = clusterUrl, SkipTlsVerification = true,
            ResourceReferences = new List<EndpointResourceReference> { new() { Type = EndpointResourceType.AuthenticationAccount, ResourceId = accountId } }
        }, CancellationToken.None)).MachineId);

        var draft = new TestKubernetesApiConnectionCommand { SpaceId = SpaceId, MachineId = machineId, ClusterUrl = clusterUrl, Namespace = "kube-system", SkipTlsVerification = true };
        var result = await _fixture.Run<ITargetConnectionTester, ConnectionTestResult>(tester => tester.TestDraftKubernetesApiAsync(draft, CancellationToken.None)).WaitAsync(TimeSpan.FromMinutes(3));

        result.Successful.ShouldBeTrue($"the saved target's account must be used; output: {result.Output}");
    }
}
