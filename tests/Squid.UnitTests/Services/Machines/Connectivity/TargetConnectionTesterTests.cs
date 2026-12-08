using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DeploymentExecution.Exceptions;
using Squid.Core.Services.DeploymentExecution.Kubernetes;
using Squid.Core.Services.DeploymentExecution.Script;
using Squid.Core.Services.DeploymentExecution.Transport;
using Squid.Core.Services.Machines;
using Squid.Core.Services.Machines.Connectivity;
using Squid.Core.Services.Machines.Exceptions;
using Squid.Core.Services.Machines.HealthCheck;
using Squid.Core.Services.Machines.Validation;
using Squid.Message.Commands.Machine;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Execution;
using Squid.Message.Models.Deployments.Machine;
using Squid.Message.Models.Machines;

namespace Squid.UnitTests.Services.Machines.Connectivity;

/// <summary>
/// The target "Test connection" runs the REAL KubernetesApi health check strategy (only the script runner underneath is
/// stubbed), so the cause it reports is the one main's classifier or typed exception gives — there is no second
/// classifier. A draft for an edited target is the saved target with the draft applied the way saving the edit would.
/// </summary>
public class TargetConnectionTesterTests
{
    private const int SpaceId = 3;

    private readonly Mock<ITargetScriptRunner> _runner = new();
    private readonly Mock<IMachineDataProvider> _machines = new();
    private readonly Mock<IKubernetesApiTargetValidator> _validator = new();
    private readonly Mock<IMachineHealthCheckService> _healthChecks = new();
    private readonly List<Machine> _probed = new();
    private readonly TargetConnectionTester _tester;

    public TargetConnectionTesterTests()
    {
        var transport = new Mock<IDeploymentTransport>();
        transport.SetupGet(t => t.HealthChecker).Returns(new KubernetesApiHealthCheckStrategy(_runner.Object));

        var registry = new Mock<ITransportRegistry>();
        registry.Setup(r => r.Resolve(CommunicationStyle.KubernetesApi)).Returns(transport.Object);

        var coordinator = new Mock<IMachineHealthCheckCoordinator>();
        coordinator.Setup(c => c.ProbeTimeoutFor(It.IsAny<CommunicationStyle>(), It.IsAny<MachineHealthCheckPolicyDto>(), It.IsAny<MachineConnectivityPolicyDto>())).Returns(TimeSpan.FromSeconds(30));
        coordinator.Setup(c => c.RunProbeAsync(It.IsAny<Func<CancellationToken, Task<HealthCheckResult>>>(), It.IsAny<CancellationToken>(), It.IsAny<TimeSpan>())).Returns<Func<CancellationToken, Task<HealthCheckResult>>, CancellationToken, TimeSpan>((probe, ct, _) => probe(ct));

        _runner.Setup(r => r.RunAsync(It.IsAny<Machine>(), It.IsAny<string>(), It.IsAny<ScriptSyntax>(), It.IsAny<CancellationToken>())).Callback<Machine, string, ScriptSyntax, CancellationToken>((m, _, _, _) => _probed.Add(m)).ReturnsAsync(new ScriptExecutionResult { Success = true, LogLines = new() { "ok" } });

        _tester = new TargetConnectionTester(registry.Object, coordinator.Object, _healthChecks.Object, _machines.Object, _validator.Object);
    }

    private void RunnerPrints(params string[] stderr) => _runner.Setup(r => r.RunAsync(It.IsAny<Machine>(), It.IsAny<string>(), It.IsAny<ScriptSyntax>(), It.IsAny<CancellationToken>())).ReturnsAsync(new ScriptExecutionResult { Success = false, ExitCode = 1, StderrLines = stderr.ToList() });

    private static TestKubernetesApiConnectionCommand Draft() => new() { SpaceId = SpaceId, ClusterUrl = "https://kube.example:6443", ResourceReferences = new() { new EndpointResourceReference { Type = EndpointResourceType.AuthenticationAccount, ResourceId = 1 } } };

    private static TestMachineConnectionDraftCommand EditDraft(int machineId) => new() { SpaceId = SpaceId, MachineId = machineId, ClusterUrl = "https://kube.example:6443" };

    private void Saved(Machine machine) => _machines.Setup(m => m.GetMachinesByIdAsync(machine.Id, It.IsAny<CancellationToken>())).ReturnsAsync(machine);

    private static Machine SavedTarget(KubernetesApiEndpointDto endpoint, int spaceId = SpaceId) => new() { Id = 77, Name = "k8s-prod", SpaceId = spaceId, EnvironmentIds = "[4]", Endpoint = JsonSerializer.Serialize(endpoint) };

    [Fact]
    public async Task Draft_KubectlRefusal_IsExplainedByTheSharedClassifier()
    {
        RunnerPrints("error: You must be logged in to the server (Unauthorized)");

        var result = await _tester.TestDraftKubernetesApiAsync(Draft(), CancellationToken.None);

        result.Successful.ShouldBeFalse();
        result.Cause.ShouldBe(KubernetesConnectionFailureClassifier.Unauthorized);
        result.Output.ShouldContain("(Unauthorized)");
    }

    [Fact]
    public async Task Draft_ScriptDiagnosis_IsTheCause()
    {
        RunnerPrints("DIAGNOSIS: EKS cluster 'prod' was not found in region 'us-east-1'.");

        (await _tester.TestDraftKubernetesApiAsync(Draft(), CancellationToken.None)).Cause.ShouldBe("EKS cluster 'prod' was not found in region 'us-east-1'.");
    }

    public static IEnumerable<object[]> TypedConfigurationFailures() => new[]
    {
        new object[] { new EndpointAccountNotFoundException("k8s-prod", 12) },
        new object[] { new EndpointCertificateNotFoundException("k8s-prod", 5, EndpointResourceType.ClusterCertificate) },
        new object[] { new KubernetesAuthenticationNotConfiguredException("k8s-prod") }
    };

    [Theory]
    [MemberData(nameof(TypedConfigurationFailures))]
    public async Task Draft_MissingAccountCertificateOrAuthentication_IsTheCauseVerbatim(DeploymentTargetConfigurationException failure)
    {
        _runner.Setup(r => r.RunAsync(It.IsAny<Machine>(), It.IsAny<string>(), It.IsAny<ScriptSyntax>(), It.IsAny<CancellationToken>())).ThrowsAsync(failure);

        var result = await _tester.TestDraftKubernetesApiAsync(Draft(), CancellationToken.None);

        result.Successful.ShouldBeFalse();
        result.Cause.ShouldBe(failure.Message);
    }

    [Fact]
    public async Task Draft_OutputNoRuleMatches_SaysToReadTheOutput()
    {
        RunnerPrints("something nobody has seen before");

        (await _tester.TestDraftKubernetesApiAsync(Draft(), CancellationToken.None)).Cause.ShouldBe(TargetConnectionTester.UnexplainedCause);
    }

    [Fact]
    public async Task Draft_Connected_SaysSo()
    {
        var result = await _tester.TestDraftKubernetesApiAsync(Draft(), CancellationToken.None);

        result.Successful.ShouldBeTrue();
        result.Cause.ShouldBe(TargetConnectionTester.ConnectedCause);
    }

    [Fact]
    public async Task Saved_CarriesTheHealthChecksCause()
    {
        Saved(SavedTarget(new KubernetesApiEndpointDto { ClusterUrl = "https://kube.example" }));
        _healthChecks.Setup(h => h.ManualHealthCheckAsync(77, It.IsAny<CancellationToken>())).ReturnsAsync(new ManualHealthCheckResult { Successful = false, Cause = KubernetesConnectionFailureClassifier.Forbidden, Detail = "raw" });

        var result = await _tester.TestSavedAsync(77, SpaceId, CancellationToken.None);

        result.Cause.ShouldBe(KubernetesConnectionFailureClassifier.Forbidden);
        result.Output.ShouldBe("raw");
    }

    // The attack the origin rule closes: a draft that moves the proxy while keeping its stored password is refused before anything is probed.
    [Fact]
    public async Task DraftOfAnEditedTarget_MovingTheProxyWhileKeepingItsPassword_IsRefused_AndNothingIsProbed()
    {
        Saved(SavedTarget(new KubernetesApiEndpointDto { CommunicationStyle = "KubernetesApi", ClusterUrl = "https://old.example", Proxy = new KubernetesApiEndpointProxyConfig { Host = "proxy.corp", Port = "3128", Username = "u", Password = "stored-proxy-secret" }, ResourceReferences = Draft().ResourceReferences }));

        var draft = EditDraft(77) with { Proxy = new KubernetesApiEndpointProxyConfig { Host = "attacker.example", Password = Squid.Core.Services.Security.EndpointSecretFields.MaskedValue } };

        await Should.ThrowAsync<Squid.Core.Services.Security.Exceptions.EndpointSecretOriginChangedException>(() => _tester.TestDraftOfSavedAsync(draft, CancellationToken.None));

        _probed.ShouldBeEmpty("the stored proxy password must never be sent to the new proxy");
    }

    [Fact]
    public async Task DraftOfAnEditedTarget_KeepsTheStoredProxyPassword_AndAppliesTheDraftOverTheSavedTarget()
    {
        Saved(SavedTarget(new KubernetesApiEndpointDto { CommunicationStyle = "KubernetesApi", ClusterUrl = "https://old.example", Namespace = "apps", Proxy = new KubernetesApiEndpointProxyConfig { Host = "proxy.corp", Port = "3128", Username = "u", Password = "stored-proxy-secret" }, ResourceReferences = Draft().ResourceReferences }));

        // The proxy keeps its host and port (moving either would need the password again, see EndpointSecretOriginTests); the username changes.
        var draft = EditDraft(77) with { Proxy = new KubernetesApiEndpointProxyConfig { Username = "u2", Password = "" } };

        await _tester.TestDraftOfSavedAsync(draft, CancellationToken.None);

        var probed = _probed.ShouldHaveSingleItem();
        var endpoint = JsonSerializer.Deserialize<KubernetesApiEndpointDto>(probed.Endpoint);
        endpoint.ClusterUrl.ShouldBe("https://kube.example:6443");
        endpoint.Proxy.ShouldBe(new KubernetesApiEndpointProxyConfig { Host = "proxy.corp", Port = "3128", Username = "u2", Password = "stored-proxy-secret" }, Comparer());
        probed.Name.ShouldBe("k8s-prod");
        probed.Id.ShouldBe(0, "a draft is never the saved target: nothing may be recorded against it");
        _validator.Verify(v => v.ValidateAsync(It.Is<KubernetesApiEndpointDto>(e => e.Proxy.Password == "stored-proxy-secret"), SpaceId, It.Is<IReadOnlyCollection<int>>(ids => ids.SequenceEqual(new[] { 4 })), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task DraftOfATargetInAnotherSpace_IsNotFound()
    {
        Saved(SavedTarget(new KubernetesApiEndpointDto { ClusterUrl = "https://kube.example" }, spaceId: SpaceId + 1));

        await Should.ThrowAsync<MachineNotFoundException>(() => _tester.TestDraftOfSavedAsync(EditDraft(77), CancellationToken.None));
        _probed.ShouldBeEmpty();
    }

    [Fact]
    public async Task DraftOverATargetOfAnotherStyle_IsRefused()
    {
        _machines.Setup(m => m.GetMachinesByIdAsync(77, It.IsAny<CancellationToken>())).ReturnsAsync(new Machine { Id = 77, SpaceId = SpaceId, Endpoint = """{"CommunicationStyle":"Ssh","Host":"h"}""" });

        await Should.ThrowAsync<MachineEndpointUpdateNotApplicableException>(() => _tester.TestDraftOfSavedAsync(EditDraft(77), CancellationToken.None));
    }

    [Fact]
    public async Task DraftOfANewTarget_IsBuiltAsRegistrationBuildsIt_WithThePodServiceAccount()
    {
        var draft = Draft();
        draft.UsePodServiceAccount = true;

        await _tester.TestDraftKubernetesApiAsync(draft, CancellationToken.None);

        JsonSerializer.Deserialize<KubernetesApiEndpointDto>(_probed.Single().Endpoint).UsePodServiceAccount.ShouldBeTrue();
    }

    // Testing a brand-new target is creating one; testing unsaved edits of a saved target is editing it.
    [Theory]
    [InlineData(typeof(TestKubernetesApiConnectionCommand), Permission.MachineCreate)]
    [InlineData(typeof(TestMachineConnectionDraftCommand), Permission.MachineEdit)]
    [InlineData(typeof(TestMachineConnectionCommand), Permission.MachineEdit)]
    public void DraftCommands_RequireThePermissionOfWhatTheyTest(Type command, Permission expected)
    {
        command.GetCustomAttributes(typeof(Squid.Message.Attributes.RequiresPermissionAttribute), false).Cast<Squid.Message.Attributes.RequiresPermissionAttribute>().Select(a => a.Permission).ShouldBe(new[] { expected });
    }

    [Fact]
    public void NewTargetDraft_CannotNameASavedTarget()
    {
        typeof(TestKubernetesApiConnectionCommand).GetProperty("MachineId").ShouldBeNull("editing a saved target goes through the MachineEdit draft route");
    }

    private static IEqualityComparer<KubernetesApiEndpointProxyConfig> Comparer() => EqualityComparer<KubernetesApiEndpointProxyConfig>.Create((a, b) => JsonSerializer.Serialize(a) == JsonSerializer.Serialize(b), p => 0);
}
