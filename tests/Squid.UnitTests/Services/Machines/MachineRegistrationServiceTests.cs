using Squid.UnitTests.Services.Authorization;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Squid.Core.Halibut;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Authorization.Exceptions;
using Squid.Core.Services.Authorization.Scopes;
using Squid.Core.Services.Deployments.Environments;
using Squid.Core.Services.Machines;
using Squid.Core.Services.Machines.Exceptions;
using Squid.Core.Services.Security;
using Squid.Core.Services.Spaces;
using Squid.Core.Services.Spaces.Exceptions;
using Squid.Core.Settings.Security;
using Squid.Core.Settings.SelfCert;
using Squid.Message.Commands.Machine;
using Squid.Message.Enums;
using Squid.Message.Models.Authorization;
using Squid.Message.Models.Deployments.Machine;
using DeploymentEnvironment = Squid.Core.Persistence.Entities.Deployments.Environment;

namespace Squid.UnitTests.Services.Machines;

public class MachineRegistrationServiceTests
{
    private readonly Mock<IMachineDataProvider> _machineDataProvider = new();
    private readonly Mock<IMachinePolicyDataProvider> _policyDataProvider = new();
    private readonly Mock<IEnvironmentDataProvider> _environmentDataProvider = new();
    private readonly Mock<IPollingTrustDistributor> _trustDistributor = new();
    private readonly SelfCertSetting _selfCertSetting;
    private readonly MachineRegistrationService _service;

    public MachineRegistrationServiceTests()
    {
        var (pfxBytes, password) = GenerateSelfSignedPfx();

        _selfCertSetting = new SelfCertSetting
        {
            Base64 = Convert.ToBase64String(pfxBytes),
            Password = password
        };

        _service = new MachineRegistrationService(
            _machineDataProvider.Object, _policyDataProvider.Object, _environmentDataProvider.Object, _trustDistributor.Object, _selfCertSetting, new SpaceResourcesFake().Validator);
    }

    [Theory]
    [InlineData("TEST,PRD", "Test,Prd")]
    [InlineData("test,prd", "Test,Prd")]
    [InlineData("Test,Prd", "Test,Prd")]
    public async Task RegisterAgent_EnvironmentNamesResolvedCaseInsensitively(string inputNames, string dbNames)
    {
        var dbEnvs = dbNames.Split(',')
            .Select((name, i) => new DeploymentEnvironment { Id = i + 1, Name = name })
            .ToList();

        _environmentDataProvider
            .Setup(x => x.GetEnvironmentsByNamesAsync(It.IsAny<List<string>>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(dbEnvs);

        _machineDataProvider
            .Setup(x => x.GetMachineBySubscriptionIdAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Machine)null);

        Machine captured = null;
        _machineDataProvider
            .Setup(x => x.AddMachineAsync(It.IsAny<Machine>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Callback<Machine, bool, CancellationToken>((m, _, _) => captured = m)
            .Returns(Task.CompletedTask);

        await _service.RegisterKubernetesAgentAsync(CreateCommand(environments: inputNames), CancellationToken.None);

        captured.ShouldNotBeNull();
        captured.EnvironmentIds.ShouldBe("[1,2]");
    }

    /// <summary>
    /// An agent that names no space (SpaceId 0) looks its environment names up with no space, and the real space guard leaves environments
    /// found that way alone, even inside a message authorized in a space: the machine is saved with every environment found, as before.
    /// </summary>
    [Fact]
    public async Task RegisterAgent_NamingNoSpace_BindsTheEnvironmentsFoundInAnySpace()
    {
        var guard = new ResourceScopeFilter(Mock.Of<Squid.Core.Persistence.Db.IRepository>(), ProjectAccessMocks.Reader());
        guard.Enter(new object(), new ResourceScopeFrame([new PermissionGrants(Permission.MachineCreate, [RoleScopeGrant.Unrestricted]) { SpaceId = 1 }]));
        _environmentDataProvider.Setup(x => x.GetEnvironmentsByNamesAsync(It.IsAny<List<string>>(), 0, It.IsAny<CancellationToken>())).ReturnsAsync([new DeploymentEnvironment { Id = 1, Name = "Test", SpaceId = 1 }, new DeploymentEnvironment { Id = 2, Name = "Prd", SpaceId = 2 }]);
        _machineDataProvider.Setup(x => x.GetMachineBySubscriptionIdAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync((Machine)null);
        Machine saved = null;
        _machineDataProvider.Setup(x => x.AddMachineAsync(It.IsAny<Machine>(), It.IsAny<bool>(), It.IsAny<CancellationToken>())).Callback<Machine, bool, CancellationToken>((m, _, _) => saved = m).Returns(Task.CompletedTask);
        var service = new MachineRegistrationService(_machineDataProvider.Object, _policyDataProvider.Object, _environmentDataProvider.Object, _trustDistributor.Object, _selfCertSetting, new SpaceResourcesFake().Validator, scopeGuard: guard);

        await service.RegisterKubernetesAgentAsync(CreateCommand(environments: "Test,Prd", spaceId: 0), CancellationToken.None);

        saved.EnvironmentIds.ShouldBe("[1,2]");
    }

    /// <summary>
    /// A machine registered without a space (SpaceId 0) re-registers in place even inside a message authorized in a space, as before; a
    /// machine of another named space is refused.
    /// </summary>
    [Theory]
    [InlineData(0, false)]
    [InlineData(1, false)]
    [InlineData(2, true)]
    public async Task RegisterAgent_ReRegistration_OfAMachineOfNoSpace_IsNeverRefused(int existingSpaceId, bool refused)
    {
        var guard = new ResourceScopeFilter(Mock.Of<Squid.Core.Persistence.Db.IRepository>(), ProjectAccessMocks.Reader());
        guard.Enter(new object(), new ResourceScopeFrame([new PermissionGrants(Permission.MachineCreate, [RoleScopeGrant.Unrestricted]) { SpaceId = 1 }]));
        _machineDataProvider.Setup(x => x.GetMachineBySubscriptionIdAsync("sub-123", It.IsAny<CancellationToken>())).ReturnsAsync(new Machine { Id = 42, SpaceId = existingSpaceId, Endpoint = "{}" });
        var service = new MachineRegistrationService(_machineDataProvider.Object, _policyDataProvider.Object, _environmentDataProvider.Object, _trustDistributor.Object, _selfCertSetting, new SpaceResourcesFake().Validator, scopeGuard: guard);

        var ex = await Record.ExceptionAsync(() => service.RegisterKubernetesAgentAsync(CreateCommand(subscriptionId: "sub-123", environments: "", spaceId: 0), CancellationToken.None));

        (ex is ResourceInUngrantedSpaceException).ShouldBe(refused, customMessage: ex?.ToString());
        if (!refused) ex.ShouldBeNull();
    }

    [Fact]
    public async Task RegisterAgent_NamedEnvironments_AreCheckedAgainstTheCallersScope_BeforeTheMachineIsSaved()
    {
        var guard = new Mock<IResourceScopeGuard>();
        guard.Setup(g => g.EnsureAsync(It.IsAny<int>(), It.IsAny<IReadOnlyCollection<ResourceScopeTarget>>(), It.IsAny<CancellationToken>())).Throws(new PermissionDeniedException(Permission.MachineCreate, "out of scope"));
        _environmentDataProvider.Setup(x => x.GetEnvironmentsByNamesAsync(It.IsAny<List<string>>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync([new DeploymentEnvironment { Id = 1, Name = "Test" }, new DeploymentEnvironment { Id = 2, Name = "Prd" }]);
        var service = new MachineRegistrationService(_machineDataProvider.Object, _policyDataProvider.Object, _environmentDataProvider.Object, _trustDistributor.Object, _selfCertSetting, new SpaceResourcesFake().Validator, scopeGuard: guard.Object);

        await Should.ThrowAsync<PermissionDeniedException>(() => service.RegisterKubernetesAgentAsync(CreateCommand(environments: "Test,Prd"), CancellationToken.None));

        guard.Verify(g => g.EnsureAsync(It.IsAny<int>(), It.Is<IReadOnlyCollection<ResourceScopeTarget>>(t => t.Select(x => x.EnvironmentId).SequenceEqual(new int?[] { 1, 2 })), It.IsAny<CancellationToken>()), Times.Once);
        _machineDataProvider.Verify(x => x.AddMachineAsync(It.IsAny<Machine>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task RegisterAgent_NoMatchingEnvironments_EnvironmentIdsEmpty()
    {
        _environmentDataProvider
            .Setup(x => x.GetEnvironmentsByNamesAsync(It.IsAny<List<string>>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<DeploymentEnvironment>());

        _machineDataProvider
            .Setup(x => x.GetMachineBySubscriptionIdAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Machine)null);

        Machine captured = null;
        _machineDataProvider
            .Setup(x => x.AddMachineAsync(It.IsAny<Machine>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Callback<Machine, bool, CancellationToken>((m, _, _) => captured = m)
            .Returns(Task.CompletedTask);

        await _service.RegisterKubernetesAgentAsync(CreateCommand(environments: "NONEXISTENT"), CancellationToken.None);

        captured.ShouldNotBeNull();
        captured.EnvironmentIds.ShouldBe("[]");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public async Task RegisterAgent_EmptyEnvironments_EnvironmentIdsEmpty(string environments)
    {
        _machineDataProvider
            .Setup(x => x.GetMachineBySubscriptionIdAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Machine)null);

        Machine captured = null;
        _machineDataProvider
            .Setup(x => x.AddMachineAsync(It.IsAny<Machine>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Callback<Machine, bool, CancellationToken>((m, _, _) => captured = m)
            .Returns(Task.CompletedTask);

        await _service.RegisterKubernetesAgentAsync(CreateCommand(environments: environments), CancellationToken.None);

        captured.ShouldNotBeNull();
        captured.EnvironmentIds.ShouldBe("[]");
        _environmentDataProvider.Verify(
            x => x.GetEnvironmentsByNamesAsync(It.IsAny<List<string>>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task RegisterAgent_ReRegistration_IsCheckedAgainstTheExistingMachinesSpace_BeforeItIsUpdated()
    {
        var guard = new Mock<IResourceScopeGuard>();
        guard.Setup(g => g.EnsureAsync(7, It.IsAny<IReadOnlyCollection<ResourceScopeTarget>>(), It.IsAny<CancellationToken>())).Throws(new ResourceInUngrantedSpaceException(7, 1));
        _machineDataProvider.Setup(x => x.GetMachineBySubscriptionIdAsync("sub-123", It.IsAny<CancellationToken>())).ReturnsAsync(new Machine { Id = 42, SpaceId = 7, Endpoint = "{}" });
        var service = new MachineRegistrationService(_machineDataProvider.Object, _policyDataProvider.Object, _environmentDataProvider.Object, _trustDistributor.Object, _selfCertSetting, new SpaceResourcesFake().Validator, scopeGuard: guard.Object);

        await Should.ThrowAsync<ResourceInUngrantedSpaceException>(() => service.RegisterKubernetesAgentAsync(CreateCommand(subscriptionId: "sub-123", environments: ""), CancellationToken.None));

        _machineDataProvider.Verify(x => x.UpdateMachineAsync(It.IsAny<Machine>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task RegisterAgent_ReRegistration_UpdatesEnvironmentIds()
    {
        var existing = new Machine
        {
            Id = 42,
            Name = "existing-agent",
            EnvironmentIds = "99",
            Roles = "old-role",
            Endpoint = "{}"
        };

        _machineDataProvider
            .Setup(x => x.GetMachineBySubscriptionIdAsync("sub-123", It.IsAny<CancellationToken>()))
            .ReturnsAsync(existing);

        _environmentDataProvider
            .Setup(x => x.GetEnvironmentsByNamesAsync(It.IsAny<List<string>>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<DeploymentEnvironment>
            {
                new() { Id = 1, Name = "Test" },
                new() { Id = 2, Name = "Production" }
            });

        Machine captured = null;
        _machineDataProvider
            .Setup(x => x.UpdateMachineAsync(It.IsAny<Machine>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Callback<Machine, bool, CancellationToken>((m, _, _) => captured = m)
            .Returns(Task.CompletedTask);

        var result = await _service.RegisterKubernetesAgentAsync(
            CreateCommand(subscriptionId: "sub-123", environments: "Test,Production"), CancellationToken.None);

        result.MachineId.ShouldBe(42);
        captured.ShouldNotBeNull();
        captured.EnvironmentIds.ShouldBe("[1,2]");
    }

    /// <summary>
    /// Agents register again on every start, naming the space they were installed with (1 by default). An environment named but not found in
    /// that space must not silently take the machine out of its environments, where deployments stop finding it.
    /// </summary>
    [Theory]
    [InlineData("KubernetesAgent", "Test,Production", "[1,2]")]
    [InlineData("KubernetesAgent", "Test,prod-in-other-space", "[7]")]
    [InlineData("TentaclePolling", "Test,Production", "[1,2]")]
    [InlineData("TentaclePolling", "Test,prod-in-other-space", "[7]")]
    [InlineData("TentacleListening", "Test,Production", "[1,2]")]
    [InlineData("TentacleListening", "Test,prod-in-other-space", "[7]")]
    [InlineData("KubernetesAgent", "test,TEST", "[1]")]
    public async Task ReRegistration_KeepsStoredEnvironments_WhenANamedOneIsNotFoundInTheSpace(string transport, string environments, string expected)
    {
        var existing = new Machine { Id = 42, Name = "existing", EnvironmentIds = "[7]", Endpoint = "{}" };
        var known = new[] { new DeploymentEnvironment { Id = 1, Name = "Test" }, new DeploymentEnvironment { Id = 2, Name = "Production" } };
        _machineDataProvider.Setup(x => x.GetMachineBySubscriptionIdAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(existing);
        _machineDataProvider.Setup(x => x.GetMachineByEndpointUriAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(existing);
        _environmentDataProvider.Setup(x => x.GetEnvironmentsByNamesAsync(It.IsAny<List<string>>(), 1, It.IsAny<CancellationToken>())).ReturnsAsync((List<string> names, int _, CancellationToken _) => known.Where(e => names.Contains(e.Name, StringComparer.OrdinalIgnoreCase)).ToList());
        Machine saved = null;
        _machineDataProvider.Setup(x => x.UpdateMachineAsync(It.IsAny<Machine>(), It.IsAny<bool>(), It.IsAny<CancellationToken>())).Callback<Machine, bool, CancellationToken>((m, _, _) => saved = m).Returns(Task.CompletedTask);

        await ReRegisterAsync(transport, environments);

        saved.EnvironmentIds.ShouldBe(expected);
    }

    private Task ReRegisterAsync(string transport, string environments) => transport switch
    {
        "KubernetesAgent" => _service.RegisterKubernetesAgentAsync(CreateCommand(environments: environments), CancellationToken.None),
        "TentaclePolling" => _service.RegisterTentaclePollingAsync(new RegisterTentaclePollingCommand { MachineName = "existing", SpaceId = 1, Environments = environments, Thumbprint = "AABBCCDD", SubscriptionId = "sub-1" }, CancellationToken.None),
        _ => _service.RegisterTentacleListeningAsync(new RegisterTentacleListeningCommand { MachineName = "existing", SpaceId = 1, Environments = environments, Uri = "https://10.0.0.1:10933/", Thumbprint = "AABBCCDD" }, CancellationToken.None)
    };

    [Fact]
    public async Task RegisterAgent_NewRegistration_StoresAgentVersion()
    {
        _environmentDataProvider
            .Setup(x => x.GetEnvironmentsByNamesAsync(It.IsAny<List<string>>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<DeploymentEnvironment>());

        _machineDataProvider
            .Setup(x => x.GetMachineBySubscriptionIdAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Machine)null);

        Machine captured = null;
        _machineDataProvider
            .Setup(x => x.AddMachineAsync(It.IsAny<Machine>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Callback<Machine, bool, CancellationToken>((m, _, _) => captured = m)
            .Returns(Task.CompletedTask);

        await _service.RegisterKubernetesAgentAsync(CreateCommand(agentVersion: "1.0.3"), CancellationToken.None);

        captured.ShouldNotBeNull();
        var endpoint = JsonSerializer.Deserialize<KubernetesAgentEndpointDto>(captured.Endpoint);
        endpoint.AgentVersion.ShouldBe("1.0.3");
    }

    [Fact]
    public async Task RegisterAgent_ReRegistration_UpdatesAgentVersion()
    {
        var existing = new Machine
        {
            Id = 42,
            Name = "existing-agent",
            EnvironmentIds = "[1]",
            Roles = "[\"k8s\"]",
            Endpoint = "{}"
        };

        _machineDataProvider
            .Setup(x => x.GetMachineBySubscriptionIdAsync("sub-123", It.IsAny<CancellationToken>()))
            .ReturnsAsync(existing);

        _environmentDataProvider
            .Setup(x => x.GetEnvironmentsByNamesAsync(It.IsAny<List<string>>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<DeploymentEnvironment> { new() { Id = 1, Name = "Test" } });

        Machine captured = null;
        _machineDataProvider
            .Setup(x => x.UpdateMachineAsync(It.IsAny<Machine>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Callback<Machine, bool, CancellationToken>((m, _, _) => captured = m)
            .Returns(Task.CompletedTask);

        await _service.RegisterKubernetesAgentAsync(
            CreateCommand(subscriptionId: "sub-123", agentVersion: "1.0.3"), CancellationToken.None);

        captured.ShouldNotBeNull();
        var endpoint = JsonSerializer.Deserialize<KubernetesAgentEndpointDto>(captured.Endpoint);
        endpoint.AgentVersion.ShouldBe("1.0.3");
    }

    [Fact]
    public async Task RegisterAgent_NewRegistration_StoresEndpointMetadata()
    {
        _environmentDataProvider
            .Setup(x => x.GetEnvironmentsByNamesAsync(It.IsAny<List<string>>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<DeploymentEnvironment>());

        _machineDataProvider
            .Setup(x => x.GetMachineBySubscriptionIdAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Machine)null);

        Machine captured = null;
        _machineDataProvider
            .Setup(x => x.AddMachineAsync(It.IsAny<Machine>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Callback<Machine, bool, CancellationToken>((m, _, _) => captured = m)
            .Returns(Task.CompletedTask);

        await _service.RegisterKubernetesAgentAsync(CreateCommand(
            releaseName: "squid-agent-12345678",
            helmNamespace: "squid-agent",
            chartRef: "oci://registry-1.docker.io/squidcd/kubernetes-agent"), CancellationToken.None);

        captured.ShouldNotBeNull();
        var endpoint = JsonSerializer.Deserialize<KubernetesAgentEndpointDto>(captured.Endpoint);
        endpoint.ShouldNotBeNull();
        endpoint.ReleaseName.ShouldBe("squid-agent-12345678");
        endpoint.HelmNamespace.ShouldBe("squid-agent");
        endpoint.ChartRef.ShouldBe("oci://registry-1.docker.io/squidcd/kubernetes-agent");
    }

    [Fact]
    public async Task RegisterAgent_ReRegistration_UpdatesEndpointMetadata()
    {
        var existing = new Machine
        {
            Id = 42,
            Name = "existing-agent",
            EnvironmentIds = "[1]",
            Roles = "[\"k8s\"]",
            Endpoint = "{}"
        };

        _machineDataProvider
            .Setup(x => x.GetMachineBySubscriptionIdAsync("sub-123", It.IsAny<CancellationToken>()))
            .ReturnsAsync(existing);

        _environmentDataProvider
            .Setup(x => x.GetEnvironmentsByNamesAsync(It.IsAny<List<string>>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<DeploymentEnvironment>());

        Machine captured = null;
        _machineDataProvider
            .Setup(x => x.UpdateMachineAsync(It.IsAny<Machine>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Callback<Machine, bool, CancellationToken>((m, _, _) => captured = m)
            .Returns(Task.CompletedTask);

        await _service.RegisterKubernetesAgentAsync(CreateCommand(
            subscriptionId: "sub-123",
            releaseName: "squid-agent-updated",
            helmNamespace: "squid-agent",
            chartRef: "oci://registry-1.docker.io/squidcd/kubernetes-agent"), CancellationToken.None);

        captured.ShouldNotBeNull();
        var endpoint = JsonSerializer.Deserialize<KubernetesAgentEndpointDto>(captured.Endpoint);
        endpoint.ShouldNotBeNull();
        endpoint.ReleaseName.ShouldBe("squid-agent-updated");
        endpoint.HelmNamespace.ShouldBe("squid-agent");
        endpoint.ChartRef.ShouldBe("oci://registry-1.docker.io/squidcd/kubernetes-agent");
    }

    // ========================================================================
    // Default policy auto-assignment
    // ========================================================================

    [Fact]
    public async Task RegisterAgent_NewRegistration_AssignsDefaultPolicy()
    {
        _policyDataProvider.Setup(x => x.GetDefaultAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MachinePolicy { Id = 42, IsDefault = true, Name = "Default" });

        _environmentDataProvider
            .Setup(x => x.GetEnvironmentsByNamesAsync(It.IsAny<List<string>>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<DeploymentEnvironment>());

        _machineDataProvider
            .Setup(x => x.GetMachineBySubscriptionIdAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Machine)null);

        Machine captured = null;
        _machineDataProvider
            .Setup(x => x.AddMachineAsync(It.IsAny<Machine>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Callback<Machine, bool, CancellationToken>((m, _, _) => captured = m)
            .Returns(Task.CompletedTask);

        await _service.RegisterKubernetesAgentAsync(CreateCommand(), CancellationToken.None);

        captured.ShouldNotBeNull();
        captured.MachinePolicyId.ShouldBe(42);
    }

    [Fact]
    public async Task RegisterAgent_NoDefaultPolicy_MachinePolicyIdRemainsNull()
    {
        _policyDataProvider.Setup(x => x.GetDefaultAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((MachinePolicy)null);

        _environmentDataProvider
            .Setup(x => x.GetEnvironmentsByNamesAsync(It.IsAny<List<string>>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<DeploymentEnvironment>());

        _machineDataProvider
            .Setup(x => x.GetMachineBySubscriptionIdAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Machine)null);

        Machine captured = null;
        _machineDataProvider
            .Setup(x => x.AddMachineAsync(It.IsAny<Machine>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Callback<Machine, bool, CancellationToken>((m, _, _) => captured = m)
            .Returns(Task.CompletedTask);

        await _service.RegisterKubernetesAgentAsync(CreateCommand(), CancellationToken.None);

        captured.ShouldNotBeNull();
        captured.MachinePolicyId.ShouldBeNull();
    }

    [Fact]
    public async Task RegisterAgent_ReRegistration_DoesNotReassignPolicy()
    {
        var existing = new Machine
        {
            Id = 42, Name = "existing-agent", EnvironmentIds = "[1]", Roles = "[\"k8s\"]",
            Endpoint = "{}", MachinePolicyId = 99
        };

        _machineDataProvider
            .Setup(x => x.GetMachineBySubscriptionIdAsync("sub-123", It.IsAny<CancellationToken>()))
            .ReturnsAsync(existing);

        _environmentDataProvider
            .Setup(x => x.GetEnvironmentsByNamesAsync(It.IsAny<List<string>>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<DeploymentEnvironment>());

        await _service.RegisterKubernetesAgentAsync(CreateCommand(subscriptionId: "sub-123"), CancellationToken.None);

        _policyDataProvider.Verify(x => x.GetDefaultAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
        existing.MachinePolicyId.ShouldBe(99);
    }

    [Fact]
    public async Task RegisterKubernetesApi_NewRegistration_AssignsDefaultPolicy()
    {
        _policyDataProvider.Setup(x => x.GetDefaultAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MachinePolicy { Id = 42, IsDefault = true, Name = "Default" });

        Machine captured = null;
        _machineDataProvider
            .Setup(x => x.AddMachineAsync(It.IsAny<Machine>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Callback<Machine, bool, CancellationToken>((m, _, _) => captured = m)
            .Returns(Task.CompletedTask);

        await _service.RegisterKubernetesApiAsync(new RegisterKubernetesApiCommand
        {
            MachineName = "test-api",
            ClusterUrl = "https://cluster.local",
            SpaceId = 1,
        }, CancellationToken.None);

        captured.ShouldNotBeNull();
        captured.MachinePolicyId.ShouldBe(42);
    }

    // ========================================================================
    // KubernetesApi Registration — Provider Config
    // ========================================================================

    [Fact]
    public async Task RegisterKubernetesApi_WithAwsEks_EndpointJsonContainsProviderConfig()
    {
        var providerConfig = JsonSerializer.Serialize(new KubernetesApiAwsEksConfig { ClusterName = "my-eks", Region = "us-west-2" });

        Machine captured = null;
        _machineDataProvider
            .Setup(x => x.AddMachineAsync(It.IsAny<Machine>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Callback<Machine, bool, CancellationToken>((m, _, _) => captured = m)
            .Returns(Task.CompletedTask);

        await _service.RegisterKubernetesApiAsync(new RegisterKubernetesApiCommand
        {
            MachineName = "test-eks",
            ClusterUrl = "https://eks.example.com",
            SpaceId = 1,
            ProviderType = Squid.Message.Enums.KubernetesApiEndpointProviderType.AwsEks,
            ProviderConfig = providerConfig,
        }, CancellationToken.None);

        captured.ShouldNotBeNull();
        var endpoint = JsonSerializer.Deserialize<KubernetesApiEndpointDto>(captured.Endpoint);
        endpoint.ProviderType.ShouldBe(Squid.Message.Enums.KubernetesApiEndpointProviderType.AwsEks);
        endpoint.ProviderConfig.ShouldNotBeNullOrEmpty();

        var awsConfig = JsonSerializer.Deserialize<KubernetesApiAwsEksConfig>(endpoint.ProviderConfig);
        awsConfig.ClusterName.ShouldBe("my-eks");
        awsConfig.Region.ShouldBe("us-west-2");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RegisterKubernetesApi_PodServiceAccountFlag_IsPersistedOnTheEndpoint(bool usePodServiceAccount)
    {
        Machine captured = null;
        _machineDataProvider
            .Setup(x => x.AddMachineAsync(It.IsAny<Machine>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Callback<Machine, bool, CancellationToken>((m, _, _) => captured = m)
            .Returns(Task.CompletedTask);

        await _service.RegisterKubernetesApiAsync(new RegisterKubernetesApiCommand { MachineName = "in-cluster", ClusterUrl = "https://kubernetes.default.svc", SpaceId = 1, UsePodServiceAccount = usePodServiceAccount }, CancellationToken.None);

        JsonSerializer.Deserialize<KubernetesApiEndpointDto>(captured.Endpoint).UsePodServiceAccount.ShouldBe(usePodServiceAccount);
    }

    [Theory]
    [InlineData(true, true)]    // Pod Service Account needs no account or certificate reference
    [InlineData(false, false)]  // everything else still needs at least one
    public void RegisterKubernetesApiValidator_ResourceReferences_OptionalOnlyForPodServiceAccount(bool usePodServiceAccount, bool expectedValid)
    {
        var validator = new Squid.Core.Validators.Machines.RegisterKubernetesApiCommandValidator();

        var result = validator.Validate(new RegisterKubernetesApiCommand { ClusterUrl = "https://kubernetes.default.svc", UsePodServiceAccount = usePodServiceAccount, ResourceReferences = new List<EndpointResourceReference>() });

        result.IsValid.ShouldBe(expectedValid);
    }

    [Theory]
    [InlineData("""{"clusterName":"prod","region":"us-east-1","useInstanceRole":true}""", true)]   // the EKS instance role logs in
    [InlineData("""{"clusterName":"prod","region":"us-east-1"}""", false)]
    [InlineData("{not json", false)]
    public void RegisterKubernetesApiValidator_ResourceReferences_OptionalForTheEksInstanceRole(string providerConfig, bool expectedValid)
    {
        var validator = new Squid.Core.Validators.Machines.RegisterKubernetesApiCommandValidator();

        var result = validator.Validate(new RegisterKubernetesApiCommand { ClusterUrl = "https://eks.example", ProviderType = Squid.Message.Enums.KubernetesApiEndpointProviderType.AwsEks, ProviderConfig = providerConfig, ResourceReferences = new List<EndpointResourceReference>() });

        result.IsValid.ShouldBe(expectedValid);
    }

    [Theory]
    [InlineData(Squid.Message.Enums.KubernetesApiEndpointProviderType.AzureAks, true)]   // az aks get-credentials supplies the URL
    [InlineData(Squid.Message.Enums.KubernetesApiEndpointProviderType.GcpGke, true)]     // gcloud ... get-credentials supplies the URL
    [InlineData(Squid.Message.Enums.KubernetesApiEndpointProviderType.AwsEks, false)]
    [InlineData(Squid.Message.Enums.KubernetesApiEndpointProviderType.None, false)]
    public void RegisterKubernetesApiValidator_ClusterUrl_OptionalOnlyForAksAndGke(Squid.Message.Enums.KubernetesApiEndpointProviderType providerType, bool expectedValid)
    {
        var validator = new Squid.Core.Validators.Machines.RegisterKubernetesApiCommandValidator();

        var result = validator.Validate(new RegisterKubernetesApiCommand { ProviderType = providerType, ResourceReferences = new List<EndpointResourceReference> { new() { Type = Squid.Message.Enums.EndpointResourceType.AuthenticationAccount, ResourceId = 1 } } });

        result.IsValid.ShouldBe(expectedValid);
    }

    [Fact]
    public async Task RegisterKubernetesApi_WithoutProvider_ProviderTypeIsNone()
    {
        Machine captured = null;
        _machineDataProvider
            .Setup(x => x.AddMachineAsync(It.IsAny<Machine>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Callback<Machine, bool, CancellationToken>((m, _, _) => captured = m)
            .Returns(Task.CompletedTask);

        await _service.RegisterKubernetesApiAsync(new RegisterKubernetesApiCommand
        {
            MachineName = "test-basic",
            ClusterUrl = "https://cluster.local",
            SpaceId = 1,
        }, CancellationToken.None);

        captured.ShouldNotBeNull();
        var endpoint = JsonSerializer.Deserialize<KubernetesApiEndpointDto>(captured.Endpoint);
        endpoint.ProviderType.ShouldBe(Squid.Message.Enums.KubernetesApiEndpointProviderType.None);
        endpoint.ProviderConfig.ShouldBeNull();
    }

    // ========================================================================
    // Trust Reconfiguration — Agent Registration
    // ========================================================================

    [Fact]
    public async Task RegisterAgent_NewRegistration_ReconfiguresTrustAfterPersist()
    {
        _environmentDataProvider
            .Setup(x => x.GetEnvironmentsByNamesAsync(It.IsAny<List<string>>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<DeploymentEnvironment>());

        _machineDataProvider
            .Setup(x => x.GetMachineBySubscriptionIdAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Machine)null);

        var callOrder = new List<string>();
        _machineDataProvider
            .Setup(x => x.AddMachineAsync(It.IsAny<Machine>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Callback(() => callOrder.Add("persist"))
            .Returns(Task.CompletedTask);
        _trustDistributor
            .Setup(t => t.ReconfigureAsync(It.IsAny<CancellationToken>()))
            .Callback(() => callOrder.Add("reconfigure"))
            .Returns(Task.CompletedTask);

        await _service.RegisterKubernetesAgentAsync(CreateCommand(), CancellationToken.None);

        callOrder.ShouldBe(new[] { "persist", "reconfigure" });
    }

    [Fact]
    public async Task RegisterAgent_ReRegistration_ReconfiguresTrustAfterPersist()
    {
        var existing = new Machine
        {
            Id = 42, Name = "existing-agent", EnvironmentIds = "[1]", Roles = "[\"k8s\"]",
            Endpoint = "{}"
        };

        _machineDataProvider
            .Setup(x => x.GetMachineBySubscriptionIdAsync("sub-123", It.IsAny<CancellationToken>()))
            .ReturnsAsync(existing);

        _environmentDataProvider
            .Setup(x => x.GetEnvironmentsByNamesAsync(It.IsAny<List<string>>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<DeploymentEnvironment>());

        var callOrder = new List<string>();
        _machineDataProvider
            .Setup(x => x.UpdateMachineAsync(It.IsAny<Machine>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Callback(() => callOrder.Add("persist"))
            .Returns(Task.CompletedTask);
        _trustDistributor
            .Setup(t => t.ReconfigureAsync(It.IsAny<CancellationToken>()))
            .Callback(() => callOrder.Add("reconfigure"))
            .Returns(Task.CompletedTask);

        await _service.RegisterKubernetesAgentAsync(CreateCommand(subscriptionId: "sub-123"), CancellationToken.None);

        callOrder.ShouldBe(new[] { "persist", "reconfigure" });
    }

    // ========================================================================
    // Ssh Registration
    // ========================================================================

    [Fact]
    public async Task RegisterSsh_PersistsMachineWithSshEndpointJson()
    {
        Machine captured = null;
        _machineDataProvider
            .Setup(x => x.AddMachineAsync(It.IsAny<Machine>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Callback<Machine, bool, CancellationToken>((m, _, _) => captured = m)
            .Returns(Task.CompletedTask);

        var result = await _service.RegisterSshAsync(new RegisterSshCommand
        {
            MachineName = "prod-ssh-01",
            SpaceId = 1,
            Host = "prod.example.com",
            Port = 2222,
            Fingerprint = "SHA256:abc123",
            RemoteWorkingDirectory = "/opt/deploy",
            Roles = new List<string> { "web", "api" },
            EnvironmentIds = new List<int> { 1, 2 },
            ResourceReferences = new List<Squid.Message.Models.Deployments.Machine.EndpointResourceReference>
            {
                new() { Type = Squid.Message.Enums.EndpointResourceType.AuthenticationAccount, ResourceId = 42 }
            }
        }, CancellationToken.None);

        result.MachineId.ShouldBe(captured.Id);
        captured.ShouldNotBeNull();
        captured.Name.ShouldBe("prod-ssh-01");
        captured.SpaceId.ShouldBe(1);
        captured.Roles.ShouldBe("[\"web\",\"api\"]");
        captured.EnvironmentIds.ShouldBe("[1,2]");

        var endpoint = JsonSerializer.Deserialize<SshEndpointDto>(captured.Endpoint);
        endpoint.CommunicationStyle.ShouldBe("Ssh");
        endpoint.Host.ShouldBe("prod.example.com");
        endpoint.Port.ShouldBe(2222);
        endpoint.Fingerprint.ShouldBe("SHA256:abc123");
        endpoint.RemoteWorkingDirectory.ShouldBe("/opt/deploy");
        endpoint.ResourceReferences.ShouldHaveSingleItem();
        endpoint.ResourceReferences[0].ResourceId.ShouldBe(42);
        endpoint.ResourceReferences[0].Type.ShouldBe(Squid.Message.Enums.EndpointResourceType.AuthenticationAccount);
    }

    [Fact]
    public async Task RegisterSsh_ProxyPassword_StoredEncryptedAtRest()
    {
        // WRITE seam: a plaintext proxy password supplied at registration must be encrypted before it
        // lands in the persisted endpoint JSON. Build the service WITH the real protector (DI injects it
        // in production); the default-ctor _service has no protector so it never exercises this branch.
        var protector = RealProtector();
        var service = new MachineRegistrationService(
            _machineDataProvider.Object, _policyDataProvider.Object, _environmentDataProvider.Object, _trustDistributor.Object, _selfCertSetting, new SpaceResourcesFake().Validator, protector);

        Machine captured = null;
        _machineDataProvider
            .Setup(x => x.AddMachineAsync(It.IsAny<Machine>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Callback<Machine, bool, CancellationToken>((m, _, _) => captured = m)
            .Returns(Task.CompletedTask);

        await service.RegisterSshAsync(new RegisterSshCommand
        {
            MachineName = "ssh-proxy", SpaceId = 1, Host = "h", Port = 22, ProxyPassword = "proxy-pw"
        }, CancellationToken.None);

        var endpoint = JsonSerializer.Deserialize<SshEndpointDto>(captured.Endpoint);
        endpoint.ProxyPassword.ShouldStartWith("SQUID_ENCRYPTED_V2:",
            customMessage: "the registered proxy password must be encrypted at rest, not persisted plaintext.");
        endpoint.ProxyPassword.ShouldNotContain("proxy-pw");
        (await protector.UnprotectAsync(endpoint.ProxyPassword, SshEndpointDto.ProxyPasswordKdfScope)).ShouldBe("proxy-pw");
    }

    private static IAtRestSecretProtector RealProtector()
    {
        var key = new byte[32];
        for (var i = 0; i < key.Length; i++) key[i] = (byte)(i + 1);

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string>
            {
                ["Security:VariableEncryption:MasterKey"] = Convert.ToBase64String(key)
            })
            .Build();

        return new AtRestSecretProtector(new VariableEncryptionService(new SecuritySetting(config)));
    }

    [Fact]
    public async Task RegisterSsh_DefaultsPortTo22WhenZero()
    {
        Machine captured = null;
        _machineDataProvider
            .Setup(x => x.AddMachineAsync(It.IsAny<Machine>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Callback<Machine, bool, CancellationToken>((m, _, _) => captured = m)
            .Returns(Task.CompletedTask);

        await _service.RegisterSshAsync(new RegisterSshCommand
        {
            MachineName = "ssh-default-port",
            SpaceId = 1,
            Host = "example.com",
            Port = 0
        }, CancellationToken.None);

        var endpoint = JsonSerializer.Deserialize<SshEndpointDto>(captured.Endpoint);
        endpoint.Port.ShouldBe(22);
    }

    [Fact]
    public async Task RegisterSsh_NullRolesAndEnvironments_StoresEmptyJsonArrays()
    {
        Machine captured = null;
        _machineDataProvider
            .Setup(x => x.AddMachineAsync(It.IsAny<Machine>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Callback<Machine, bool, CancellationToken>((m, _, _) => captured = m)
            .Returns(Task.CompletedTask);

        await _service.RegisterSshAsync(new RegisterSshCommand
        {
            MachineName = "ssh-minimal",
            SpaceId = 1,
            Host = "host.example.com"
        }, CancellationToken.None);

        captured.Roles.ShouldBe("[]");
        captured.EnvironmentIds.ShouldBe("[]");
    }

    [Fact]
    public async Task RegisterSsh_NullMachineName_GeneratesSshPrefixedName()
    {
        Machine captured = null;
        _machineDataProvider
            .Setup(x => x.AddMachineAsync(It.IsAny<Machine>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Callback<Machine, bool, CancellationToken>((m, _, _) => captured = m)
            .Returns(Task.CompletedTask);

        await _service.RegisterSshAsync(new RegisterSshCommand
        {
            MachineName = null,
            SpaceId = 1,
            Host = "host.example.com"
        }, CancellationToken.None);

        captured.Name.ShouldStartWith("ssh-");
        captured.Name.Length.ShouldBe(20);
    }

    [Fact]
    public async Task RegisterSsh_AssignsDefaultPolicy()
    {
        _policyDataProvider.Setup(x => x.GetDefaultAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MachinePolicy { Id = 77, IsDefault = true, Name = "Default" });

        Machine captured = null;
        _machineDataProvider
            .Setup(x => x.AddMachineAsync(It.IsAny<Machine>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Callback<Machine, bool, CancellationToken>((m, _, _) => captured = m)
            .Returns(Task.CompletedTask);

        await _service.RegisterSshAsync(new RegisterSshCommand
        {
            MachineName = "ssh-policy-test",
            SpaceId = 1,
            Host = "host.example.com"
        }, CancellationToken.None);

        captured.MachinePolicyId.ShouldBe(77);
    }

    [Fact]
    public async Task RegisterSsh_DuplicateNameInSpace_ThrowsMachineNameConflict()
    {
        _machineDataProvider
            .Setup(x => x.ExistsByNameAsync("duplicate-ssh", 1, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var ex = await Should.ThrowAsync<MachineNameConflictException>(() =>
            _service.RegisterSshAsync(new RegisterSshCommand
            {
                MachineName = "duplicate-ssh",
                SpaceId = 1,
                Host = "host.example.com"
            }, CancellationToken.None));

        ex.MachineName.ShouldBe("duplicate-ssh");
        ex.SpaceId.ShouldBe(1);
        ex.Message.ShouldContain("duplicate-ssh");
        // Must derive from InvalidOperationException so old `catch (InvalidOperationException)`
        // sites in callers still work — verifies non-breaking refactor.
        ex.ShouldBeAssignableTo<InvalidOperationException>();
        _machineDataProvider.Verify(
            x => x.AddMachineAsync(It.IsAny<Machine>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task RegisterTentaclePolling_DuplicateNameInSpace_ThrowsMachineNameConflict()
    {
        _machineDataProvider
            .Setup(x => x.GetMachineBySubscriptionIdAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Machine)null);
        _machineDataProvider
            .Setup(x => x.ExistsByNameAsync("duplicate-tentacle", 1, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var ex = await Should.ThrowAsync<MachineNameConflictException>(() =>
            _service.RegisterTentaclePollingAsync(new RegisterTentaclePollingCommand
            {
                MachineName = "duplicate-tentacle",
                SpaceId = 1,
                Thumbprint = "AABBCCDD",
                SubscriptionId = "new-sub"
            }, CancellationToken.None));

        ex.MachineName.ShouldBe("duplicate-tentacle");
        _machineDataProvider.Verify(
            x => x.AddMachineAsync(It.IsAny<Machine>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()),
            Times.Never);
        _trustDistributor.Verify(x => x.ReconfigureAsync(It.IsAny<CancellationToken>()), Times.Never);
        _trustDistributor.Verify(x => x.Reconfigure(), Times.Never);
    }

    // ========================================================================
    // MachinePolicyId — explicit policy selection (generic across all types)
    // ========================================================================

    [Fact]
    public async Task RegisterAgent_ExplicitPolicyId_OverridesDefault()
    {
        _policyDataProvider.Setup(x => x.GetDefaultAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MachinePolicy { Id = 1, IsDefault = true, Name = "Default" });

        _environmentDataProvider
            .Setup(x => x.GetEnvironmentsByNamesAsync(It.IsAny<List<string>>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<DeploymentEnvironment>());

        _machineDataProvider
            .Setup(x => x.GetMachineBySubscriptionIdAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Machine)null);

        Machine captured = null;
        _machineDataProvider
            .Setup(x => x.AddMachineAsync(It.IsAny<Machine>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Callback<Machine, bool, CancellationToken>((m, _, _) => captured = m)
            .Returns(Task.CompletedTask);

        var command = CreateCommand();
        command.MachinePolicyId = 99;

        await _service.RegisterKubernetesAgentAsync(command, CancellationToken.None);

        captured.ShouldNotBeNull();
        captured.MachinePolicyId.ShouldBe(99);
    }

    [Fact]
    public async Task RegisterAgent_NullPolicyId_FallsBackToDefault()
    {
        _policyDataProvider.Setup(x => x.GetDefaultAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MachinePolicy { Id = 42, IsDefault = true, Name = "Default" });

        _environmentDataProvider
            .Setup(x => x.GetEnvironmentsByNamesAsync(It.IsAny<List<string>>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<DeploymentEnvironment>());

        _machineDataProvider
            .Setup(x => x.GetMachineBySubscriptionIdAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Machine)null);

        Machine captured = null;
        _machineDataProvider
            .Setup(x => x.AddMachineAsync(It.IsAny<Machine>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Callback<Machine, bool, CancellationToken>((m, _, _) => captured = m)
            .Returns(Task.CompletedTask);

        var command = CreateCommand();
        command.MachinePolicyId = null;

        await _service.RegisterKubernetesAgentAsync(command, CancellationToken.None);

        captured.ShouldNotBeNull();
        captured.MachinePolicyId.ShouldBe(42);
    }

    // ========================================================================
    // MachinePolicyId — a new machine may use only a policy of its own space
    // ========================================================================

    public static TheoryData<string> Transports => new() { "KubernetesAgent", "KubernetesApi", "OpenClaw", "Ssh", "TentacleListening", "TentaclePolling" };

    [Theory]
    [MemberData(nameof(Transports))]
    public async Task Register_PolicyOfAnotherSpace_IsRefused_BeforeTheMachineIsSaved(string transport)
    {
        var service = ServiceWithPolicies((5, 1), (6, 2));

        var refused = await Should.ThrowAsync<ReferencesOutsideSpaceException>(() => RegisterNewAsync(service, transport, spaceId: 1, policyId: 6));

        refused.Ids.ShouldBe([6]);
        refused.Kind.ShouldBe(ResourceKind.MachinePolicy);
        _machineDataProvider.Verify(x => x.AddMachineAsync(It.IsAny<Machine>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData("KubernetesAgent", 5)]
    [InlineData("KubernetesApi", 5)]
    [InlineData("OpenClaw", 5)]
    [InlineData("Ssh", 5)]
    [InlineData("TentacleListening", 5)]
    [InlineData("TentaclePolling", 5)]
    [InlineData("KubernetesAgent", 987654)]
    [InlineData("Ssh", 987654)]
    [InlineData("TentaclePolling", 987654)]
    public async Task Register_PolicyOfItsOwnSpace_OrAnIdMatchingNothing_IsStoredAsGiven(string transport, int policyId)
    {
        var service = ServiceWithPolicies((5, 1), (6, 2));
        var captured = CaptureAddedMachine();

        await RegisterNewAsync(service, transport, spaceId: 1, policyId: policyId);

        captured().MachinePolicyId.ShouldBe(policyId);
    }

    [Theory]
    [MemberData(nameof(Transports))]
    public async Task Register_NamingNoPolicy_GetsTheDefaultOfTheMachinesSpace(string transport)
    {
        var service = ServiceWithPolicies();
        var captured = CaptureAddedMachine();

        _policyDataProvider.Setup(x => x.GetDefaultAsync(1, It.IsAny<CancellationToken>())).ReturnsAsync(new MachinePolicy { Id = 10, SpaceId = 1, IsDefault = true });
        _policyDataProvider.Setup(x => x.GetDefaultAsync(2, It.IsAny<CancellationToken>())).ReturnsAsync(new MachinePolicy { Id = 20, SpaceId = 2, IsDefault = true });

        await RegisterNewAsync(service, transport, spaceId: 2, policyId: null);

        captured().MachinePolicyId.ShouldBe(20);
    }

    private MachineRegistrationService ServiceWithPolicies(params (int Id, int SpaceId)[] policies)
    {
        var resolver = new Mock<IResourceScopeResolver>();
        var registry = new Mock<IResourceScopeResolverRegistry>();

        resolver.Setup(r => r.LocateAsync(It.IsAny<IReadOnlyCollection<int>>(), It.IsAny<CancellationToken>())).ReturnsAsync((IReadOnlyCollection<int> ids, CancellationToken _) => policies.Where(p => ids.Contains(p.Id)).Select(p => new LocatedResource(ResourceKind.MachinePolicy, p.Id, p.SpaceId, [])).ToList());
        registry.Setup(r => r.Get(ResourceKind.MachinePolicy)).Returns(resolver.Object);

        _environmentDataProvider.Setup(x => x.GetEnvironmentsByNamesAsync(It.IsAny<List<string>>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(new List<DeploymentEnvironment>());
        _machineDataProvider.Setup(x => x.GetMachineBySubscriptionIdAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync((Machine)null);

        return new MachineRegistrationService(_machineDataProvider.Object, _policyDataProvider.Object, _environmentDataProvider.Object, _trustDistributor.Object, _selfCertSetting, spaceReferences: new SpaceReferenceValidator(registry.Object));
    }

    private Func<Machine> CaptureAddedMachine()
    {
        Machine captured = null;

        _machineDataProvider.Setup(x => x.AddMachineAsync(It.IsAny<Machine>(), It.IsAny<bool>(), It.IsAny<CancellationToken>())).Callback<Machine, bool, CancellationToken>((m, _, _) => captured = m).Returns(Task.CompletedTask);

        return () => captured.ShouldNotBeNull();
    }

    private static Task RegisterNewAsync(MachineRegistrationService service, string transport, int spaceId, int? policyId) => transport switch
    {
        "KubernetesAgent" => service.RegisterKubernetesAgentAsync(new RegisterKubernetesAgentCommand { MachineName = "new", SpaceId = spaceId, SubscriptionId = "sub-new", Thumbprint = "AABBCCDD", Namespace = "default", MachinePolicyId = policyId }, CancellationToken.None),
        "KubernetesApi" => service.RegisterKubernetesApiAsync(new RegisterKubernetesApiCommand { MachineName = "new", SpaceId = spaceId, ClusterUrl = "https://cluster.local", MachinePolicyId = policyId }, CancellationToken.None),
        "OpenClaw" => service.RegisterOpenClawAsync(new RegisterOpenClawCommand { MachineName = "new", SpaceId = spaceId, BaseUrl = "https://claw.local", MachinePolicyId = policyId }, CancellationToken.None),
        "Ssh" => service.RegisterSshAsync(new RegisterSshCommand { MachineName = "new", SpaceId = spaceId, Host = "10.0.0.1", MachinePolicyId = policyId }, CancellationToken.None),
        "TentacleListening" => service.RegisterTentacleListeningAsync(new RegisterTentacleListeningCommand { MachineName = "new", SpaceId = spaceId, Uri = "https://10.0.0.1:10933/", Thumbprint = "AABBCCDD", MachinePolicyId = policyId }, CancellationToken.None),
        _ => service.RegisterTentaclePollingAsync(new RegisterTentaclePollingCommand { MachineName = "new", SpaceId = spaceId, SubscriptionId = "sub-new", Thumbprint = "AABBCCDD", MachinePolicyId = policyId }, CancellationToken.None)
    };

    // ========================================================================
    // Tentacle Listening Registration
    // ========================================================================

    [Fact]
    public async Task RegisterTentacleListening_NewMachine_CreatesWithCorrectEndpoint()
    {
        _environmentDataProvider
            .Setup(x => x.GetEnvironmentsByNamesAsync(It.IsAny<List<string>>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<DeploymentEnvironment> { new() { Id = 1, Name = "Production" } });

        _machineDataProvider
            .Setup(x => x.GetMachineByEndpointUriAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Machine)null);

        Machine captured = null;
        _machineDataProvider
            .Setup(x => x.AddMachineAsync(It.IsAny<Machine>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Callback<Machine, bool, CancellationToken>((m, _, _) => captured = m)
            .Returns(Task.CompletedTask);

        await _service.RegisterTentacleListeningAsync(new RegisterTentacleListeningCommand
        {
            MachineName = "linux-web-01",
            SpaceId = 1,
            Roles = "web-server",
            Environments = "Production",
            Uri = "https://192.168.1.100:10933/",
            Thumbprint = "AABBCCDD",
            AgentVersion = "1.0.0"
        }, CancellationToken.None);

        captured.ShouldNotBeNull();
        captured.Name.ShouldBe("linux-web-01");
        captured.EnvironmentIds.ShouldBe("[1]");
        captured.Roles.ShouldBe("[\"web-server\"]");
        captured.Endpoint.ShouldContain("TentacleListening");
        captured.Endpoint.ShouldContain("192.168.1.100:10933");
        captured.Endpoint.ShouldContain("AABBCCDD");
    }

    [Fact]
    public async Task RegisterTentacleListening_ExistingUri_UpdatesMachine()
    {
        var existing = new Machine
        {
            Id = 10, Name = "linux-web-01", EnvironmentIds = "[1]", Roles = "[\"old\"]",
            Endpoint = "{}"
        };

        _machineDataProvider
            .Setup(x => x.GetMachineByEndpointUriAsync("https://192.168.1.100:10933/", It.IsAny<CancellationToken>()))
            .ReturnsAsync(existing);

        _environmentDataProvider
            .Setup(x => x.GetEnvironmentsByNamesAsync(It.IsAny<List<string>>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<DeploymentEnvironment> { new() { Id = 2, Name = "Staging" } });

        Machine captured = null;
        _machineDataProvider
            .Setup(x => x.UpdateMachineAsync(It.IsAny<Machine>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Callback<Machine, bool, CancellationToken>((m, _, _) => captured = m)
            .Returns(Task.CompletedTask);

        var result = await _service.RegisterTentacleListeningAsync(new RegisterTentacleListeningCommand
        {
            MachineName = "linux-web-01",
            SpaceId = 1,
            Roles = "web-server",
            Environments = "Staging",
            Uri = "https://192.168.1.100:10933/",
            Thumbprint = "NEWTHUMB"
        }, CancellationToken.None);

        result.MachineId.ShouldBe(10);
        captured.ShouldNotBeNull();
        captured.Roles.ShouldBe("[\"web-server\"]");
        captured.EnvironmentIds.ShouldBe("[2]");
        captured.Endpoint.ShouldContain("NEWTHUMB");
    }

    [Fact]
    public async Task RegisterTentacleListening_ExplicitPolicyId_UsesIt()
    {
        _policyDataProvider.Setup(x => x.GetDefaultAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MachinePolicy { Id = 1, IsDefault = true, Name = "Default" });

        _environmentDataProvider
            .Setup(x => x.GetEnvironmentsByNamesAsync(It.IsAny<List<string>>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<DeploymentEnvironment>());

        _machineDataProvider
            .Setup(x => x.GetMachineByEndpointUriAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Machine)null);

        Machine captured = null;
        _machineDataProvider
            .Setup(x => x.AddMachineAsync(It.IsAny<Machine>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Callback<Machine, bool, CancellationToken>((m, _, _) => captured = m)
            .Returns(Task.CompletedTask);

        await _service.RegisterTentacleListeningAsync(new RegisterTentacleListeningCommand
        {
            MachineName = "linux-policy-test",
            SpaceId = 1,
            Uri = "https://10.0.0.5:10933/",
            Thumbprint = "AABB",
            MachinePolicyId = 55
        }, CancellationToken.None);

        captured.ShouldNotBeNull();
        captured.MachinePolicyId.ShouldBe(55);
    }

    // ========================================================================
    // Tentacle Polling Registration
    // ========================================================================

    [Fact]
    public async Task RegisterTentaclePolling_NewMachine_CreatesWithCorrectEndpoint()
    {
        _environmentDataProvider
            .Setup(x => x.GetEnvironmentsByNamesAsync(It.IsAny<List<string>>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<DeploymentEnvironment> { new() { Id = 3, Name = "Dev" } });

        _machineDataProvider
            .Setup(x => x.GetMachineBySubscriptionIdAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Machine)null);

        Machine captured = null;
        _machineDataProvider
            .Setup(x => x.AddMachineAsync(It.IsAny<Machine>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Callback<Machine, bool, CancellationToken>((m, _, _) => captured = m)
            .Returns(Task.CompletedTask);

        await _service.RegisterTentaclePollingAsync(new RegisterTentaclePollingCommand
        {
            MachineName = "linux-poll-01",
            SpaceId = 1,
            Roles = "web-server",
            Environments = "Dev",
            Thumbprint = "EEFF0011",
            SubscriptionId = "poll-sub-001",
            AgentVersion = "1.0.0"
        }, CancellationToken.None);

        captured.ShouldNotBeNull();
        captured.Name.ShouldBe("linux-poll-01");
        captured.EnvironmentIds.ShouldBe("[3]");
        captured.Roles.ShouldBe("[\"web-server\"]");
        captured.Endpoint.ShouldContain("TentaclePolling");
        captured.Endpoint.ShouldContain("poll-sub-001");
        captured.Endpoint.ShouldContain("EEFF0011");
    }

    [Fact]
    public async Task RegisterTentaclePolling_ExplicitPolicyId_UsesIt()
    {
        _policyDataProvider.Setup(x => x.GetDefaultAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MachinePolicy { Id = 1, IsDefault = true, Name = "Default" });

        _environmentDataProvider
            .Setup(x => x.GetEnvironmentsByNamesAsync(It.IsAny<List<string>>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<DeploymentEnvironment>());

        _machineDataProvider
            .Setup(x => x.GetMachineBySubscriptionIdAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Machine)null);

        Machine captured = null;
        _machineDataProvider
            .Setup(x => x.AddMachineAsync(It.IsAny<Machine>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Callback<Machine, bool, CancellationToken>((m, _, _) => captured = m)
            .Returns(Task.CompletedTask);

        await _service.RegisterTentaclePollingAsync(new RegisterTentaclePollingCommand
        {
            MachineName = "linux-poll-policy",
            SpaceId = 1,
            Thumbprint = "AABB",
            SubscriptionId = "poll-sub-002",
            MachinePolicyId = 77
        }, CancellationToken.None);

        captured.ShouldNotBeNull();
        captured.MachinePolicyId.ShouldBe(77);
    }

    private static RegisterKubernetesAgentCommand CreateCommand(
        string machineName = "test-agent",
        string thumbprint = "AABBCCDD",
        string subscriptionId = "sub-test-001",
        string roles = "k8s",
        string environments = "Test,Production",
        int spaceId = 1,
        string agentVersion = null,
        string releaseName = null,
        string helmNamespace = null,
        string chartRef = null)
    {
        return new RegisterKubernetesAgentCommand
        {
            MachineName = machineName,
            Thumbprint = thumbprint,
            SubscriptionId = subscriptionId,
            Roles = roles,
            Environments = environments,
            SpaceId = spaceId,
            Namespace = "default",
            AgentVersion = agentVersion,
            ReleaseName = releaseName,
            HelmNamespace = helmNamespace,
            ChartRef = chartRef
        };
    }

    private static (byte[] pfxBytes, string password) GenerateSelfSignedPfx()
    {
        const string password = "test";

        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=Test", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddYears(1));

        return (cert.Export(X509ContentType.Pfx, password), password);
    }
}
