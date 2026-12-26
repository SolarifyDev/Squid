using System.Linq;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DeploymentExecution.Filtering;
using Squid.Core.Services.DeploymentExecution.Handlers;
using Squid.Core.Services.DeploymentExecution.OpenClaw;
using Squid.Core.Services.DeploymentExecution.Runbooks;
using Squid.Core.Services.DeploymentExecution.Transport;
using Squid.Message.Constants;
using Squid.Message.Enums;
using Squid.Message.Enums.Deployments;
using Squid.Message.Models.Deployments.Process;
using Squid.Message.Models.Deployments.Snapshots;

namespace Squid.UnitTests.Services.Deployments.Runbooks;

public class RunbookTargetEligibilityTests
{
    [Theory]
    [InlineData(CommunicationStyle.TentacleListening)]
    [InlineData(CommunicationStyle.TentaclePolling)]
    [InlineData(CommunicationStyle.Ssh)]
    [InlineData(CommunicationStyle.KubernetesApi)]
    [InlineData(CommunicationStyle.KubernetesAgent)]
    [InlineData(CommunicationStyle.OpenClaw)]
    public void FindTargets_AcceptsAnyTransportRegisteredInTransportRegistry(CommunicationStyle style)
    {
        var registry = new Mock<ITransportRegistry>();
        registry.Setup(r => r.Resolve(style)).Returns(Mock.Of<IDeploymentTransport>());

        var machine = CreateMachine(1, spaceId: 1, envId: 10, role: "web", style: style, MachineHealthStatus.Healthy);
        var (step, action) = CreateStepAction(role: "web");

        var targets = RunbookTargetEligibility.FindTargets([machine], 1, 10, step, action, registry.Object).ToList();

        targets.ShouldHaveSingleItem().Id.ShouldBe(1);
    }

    [Fact]
    public void FindTargets_ExcludesDisabledUnavailableUnhealthyAndWrongSpaceOrRole()
    {
        var registry = new Mock<ITransportRegistry>();
        registry.Setup(r => r.Resolve(CommunicationStyle.Ssh)).Returns(Mock.Of<IDeploymentTransport>());

        var healthy = CreateMachine(1, 1, 10, "web", CommunicationStyle.Ssh, MachineHealthStatus.Healthy);
        var warnings = CreateMachine(2, 1, 10, "web", CommunicationStyle.Ssh, MachineHealthStatus.HasWarnings);
        var unavailable = CreateMachine(3, 1, 10, "web", CommunicationStyle.Ssh, MachineHealthStatus.Unavailable);
        var unhealthy = CreateMachine(4, 1, 10, "web", CommunicationStyle.Ssh, MachineHealthStatus.Unhealthy);
        var disabled = CreateMachine(5, 1, 10, "web", CommunicationStyle.Ssh, MachineHealthStatus.Healthy, isDisabled: true);
        var otherSpace = CreateMachine(6, 2, 10, "web", CommunicationStyle.Ssh, MachineHealthStatus.Healthy);
        var otherRole = CreateMachine(7, 1, 10, "db", CommunicationStyle.Ssh, MachineHealthStatus.Healthy);
        var machines = new[] { healthy, warnings, unavailable, unhealthy, disabled, otherSpace, otherRole };

        var (step, action) = CreateStepAction(role: "web");

        var targets = RunbookTargetEligibility.FindTargets(machines, 1, 10, step, action, registry.Object).ToList();
        targets.Select(m => m.Id).ShouldBe([1, 2]);

        var process = new DeploymentProcessSnapshotDataDto { StepSnapshots = [step] };
        var excluded = RunbookTargetEligibility.FindExcludedByHealth(machines, 1, 10, process, registry.Object);
        excluded.Select(m => m.Id).ShouldBe([3, 4]);
    }

    [Fact]
    public void IsEnvironmentEligible_AllowsRunOnServerStepWithZeroTargets()
    {
        var (step, _) = CreateStepAction(role: "web", runOnServer: true);
        var process = new DeploymentProcessSnapshotDataDto { StepSnapshots = [step] };

        RunbookTargetEligibility.IsEnvironmentEligible(process, spaceId: 1, environmentId: 10, machines: [])
            .ShouldBeTrue();
    }

    [Fact]
    public void IsEnvironmentEligible_RespectsActionEnvironmentScopeAndExclusion()
    {
        var registry = new Mock<ITransportRegistry>();
        registry.Setup(r => r.Resolve(CommunicationStyle.Ssh)).Returns(Mock.Of<IDeploymentTransport>());
        var machine = CreateMachine(1, 1, 10, "web", CommunicationStyle.Ssh, MachineHealthStatus.Healthy);

        var (step, action) = CreateStepAction(role: "web");
        action.ExcludedEnvironments.Add(10);
        var process = new DeploymentProcessSnapshotDataDto { StepSnapshots = [step] };

        RunbookTargetEligibility.IsEnvironmentEligible(process, 1, 10, [machine], registry.Object)
            .ShouldBeFalse();
    }

    [Theory]
    [InlineData("{\"CommunicationStyle\":\"TentaclePolling\",\"Thumbprint\":\"AABB\"}")]
    [InlineData("{\"CommunicationStyle\":\"TentacleListening\",\"Thumbprint\":\"AABB\"}")]
    [InlineData("{\"CommunicationStyle\":\"Ssh\"}")]
    [InlineData("{\"CommunicationStyle\":\"KubernetesApi\"}")]
    [InlineData("{\"CommunicationStyle\":\"OpenClaw\"}")]
    public void FindTargets_ExcludesIncompleteEndpointConfigurations(string incompleteEndpoint)
    {
        var style = CommunicationStyleParser.Parse(incompleteEndpoint);
        var registry = new Mock<ITransportRegistry>();
        registry.Setup(r => r.Resolve(style)).Returns(Mock.Of<IDeploymentTransport>());

        var machine = new Machine
        {
            Id = 99,
            Name = "incomplete",
            SpaceId = 1,
            EnvironmentIds = "[10]",
            Roles = "[\"web\"]",
            HealthStatus = MachineHealthStatus.Healthy,
            Endpoint = incompleteEndpoint
        };
        var (step, action) = CreateStepAction(role: "web");

        RunbookTargetEligibility.FindTargets([machine], 1, 10, step, action, registry.Object)
            .ShouldBeEmpty();
    }

    [Fact]
    public void FindTargets_RespectsTransportSupportedActionTypes_RejectsOpenClawForScript()
    {
        var openClawTransport = new Mock<IDeploymentTransport>();
        openClawTransport.SetupGet(t => t.Capabilities).Returns(OpenClawTransport.Capability);
        var registry = new Mock<ITransportRegistry>();
        registry.Setup(r => r.Resolve(CommunicationStyle.OpenClaw)).Returns(openClawTransport.Object);

        var machine = CreateMachine(1, spaceId: 1, envId: 10, role: "web", style: CommunicationStyle.OpenClaw, MachineHealthStatus.Healthy);
        var (scriptStep, scriptAction) = CreateStepAction(role: "web");

        RunbookTargetEligibility.FindTargets([machine], 1, 10, scriptStep, scriptAction, registry.Object)
            .ShouldBeEmpty();

        scriptAction.ActionType = SpecialVariables.ActionTypes.OpenClawInvokeTool;
        RunbookTargetEligibility.FindTargets([machine], 1, 10, scriptStep, scriptAction, registry.Object)
            .ShouldHaveSingleItem().Id.ShouldBe(1);
    }

    [Fact]
    public void IsEnvironmentEligible_IgnoresActionScriptExecutionLocationServerWithoutStepRunOnServer()
    {
        var (step, action) = CreateStepAction(role: "web", runOnServer: false);
        action.Properties[SpecialVariables.Action.ScriptExecutionLocation] = "Server";
        var process = new DeploymentProcessSnapshotDataDto { StepSnapshots = [step] };

        RunbookTargetEligibility.IsEnvironmentEligible(process, spaceId: 1, environmentId: 10, machines: [])
            .ShouldBeFalse();
    }

    [Fact]
    public void LegacyTargetRolesProperty_AlignsBetweenEligibilityMatcherAndEvaluator()
    {
        var machine = CreateMachine(1, 1, 10, "ops", CommunicationStyle.Ssh, MachineHealthStatus.Healthy);
        var (step, action) = CreateStepAction(role: "ops");
        step.Properties.Remove(SpecialVariables.Step.TargetRoles);
        step.Properties["TargetRoles"] = "ops";

        RunbookTargetEligibility.FindTargets([machine], 1, 10, step, action).ShouldHaveSingleItem().Id.ShouldBe(1);

        var stepDto = new DeploymentStepDto
        {
            Id = 10,
            Name = "Step",
            Condition = "Success",
            Properties = [new DeploymentStepPropertyDto { StepId = 10, PropertyName = "TargetRoles", PropertyValue = "ops" }]
        };

        StepRoleMatcher.RequiredRoles(stepDto).ShouldBeEmpty("ordinary deployments only read Squid.Action.TargetRoles");
        StepRoleMatcher.NormalizeRunbookRoles(stepDto);
        StepRoleMatcher.RequiredRoles(stepDto).ShouldBe(["ops"]);
        StepEligibilityEvaluator.ShouldExecuteStep(stepDto, new HashSet<string>(["ops"]), previousStepSucceeded: true).ShouldBeTrue();
        StepEligibilityEvaluator.ShouldExecuteStep(stepDto, new HashSet<string>(["web"]), previousStepSucceeded: true).ShouldBeFalse();
    }

    private static Machine CreateMachine(
        int id, int spaceId, int envId, string role, CommunicationStyle style, MachineHealthStatus health, bool isDisabled = false) => new()
    {
        Id = id,
        Name = $"machine-{id}",
        SpaceId = spaceId,
        EnvironmentIds = $"[{envId}]",
        Roles = $"[\"{role}\"]",
        HealthStatus = health,
        IsDisabled = isDisabled,
        Endpoint = ValidEndpointJson(style)
    };

    private static string ValidEndpointJson(CommunicationStyle style) => style switch
    {
        CommunicationStyle.TentacleListening => "{\"CommunicationStyle\":\"TentacleListening\",\"Uri\":\"https://127.0.0.1:10933/\",\"Thumbprint\":\"AABB\"}",
        CommunicationStyle.TentaclePolling => "{\"CommunicationStyle\":\"TentaclePolling\",\"SubscriptionId\":\"sub-1\",\"Thumbprint\":\"AABB\"}",
        CommunicationStyle.KubernetesAgent => "{\"CommunicationStyle\":\"KubernetesAgent\",\"SubscriptionId\":\"agent-1\",\"Thumbprint\":\"AABB\"}",
        CommunicationStyle.Ssh => "{\"CommunicationStyle\":\"Ssh\",\"Host\":\"10.0.0.5\"}",
        CommunicationStyle.KubernetesApi => "{\"CommunicationStyle\":\"KubernetesApi\",\"ClusterUrl\":\"https://k8s.local\"}",
        CommunicationStyle.OpenClaw => "{\"CommunicationStyle\":\"OpenClaw\",\"BaseUrl\":\"https://openclaw.local\"}",
        _ => $"{{\"CommunicationStyle\":\"{style}\"}}"
    };

    private static (DeploymentStepSnapshotDataDto Step, DeploymentActionSnapshotDataDto Action) CreateStepAction(
        string role, bool runOnServer = false)
    {
        var action = new DeploymentActionSnapshotDataDto
        {
            Id = 100,
            ActionOrder = 1,
            Name = "Action",
            ActionType = SpecialVariables.ActionTypes.Script,
            Properties = new Dictionary<string, string> { [SpecialVariables.Action.ScriptBody] = "echo ok" }
        };
        var step = new DeploymentStepSnapshotDataDto
        {
            Id = 10,
            StepOrder = 1,
            Name = "Step",
            Properties = new Dictionary<string, string>
            {
                [SpecialVariables.Step.TargetRoles] = role,
                [SpecialVariables.Step.RunOnServer] = runOnServer ? "true" : "false"
            },
            ActionSnapshots = [action]
        };
        return (step, action);
    }
}
