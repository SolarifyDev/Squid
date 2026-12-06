using System.Linq;
using Squid.Core.Services.Authorization.Scopes;
using Squid.Core.Services.Plans;
using Squid.Core.Services.Plans.Previewers.Variables;
using Squid.Core.Services.Plans.Reach;
using Squid.Message.Commands.Deployments.LifeCycle;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.LifeCycle;
using Squid.Message.Models.Deployments.Variable;

namespace Squid.UnitTests.Services.Plans;

/// <summary>
/// The one seam that says which environments a change reaches: each resource kind answers through its contributor, a kind without one reaches
/// nothing, and what a message references outside authorization (a lifecycle phase's environments, a variable's machine scope) is found.
/// </summary>
public class EnvironmentReachTests
{
    [Fact]
    public async Task EachKind_IsAnsweredByItsContributor_AndAKindWithoutOneReachesNothing()
    {
        var machines = new Mock<IEnvironmentReachContributor>();
        machines.SetupGet(c => c.Kind).Returns(ResourceKind.Machine);
        machines.Setup(c => c.EnvironmentIdsAsync(It.IsAny<IReadOnlyCollection<int>>(), It.IsAny<CancellationToken>())).ReturnsAsync([7, 8]);
        var reach = new EnvironmentReach([new EnvironmentReachContributor(), machines.Object]);

        var reached = await reach.EnvironmentIdsAsync([(ResourceKind.Environment, 3), (ResourceKind.Machine, 11), (ResourceKind.Machine, 12), (ResourceKind.Channel, 5), (ResourceKind.Environment, 0)], CancellationToken.None);

        reached.ShouldBe([3, 7, 8], ignoreOrder: true);
        machines.Verify(c => c.EnvironmentIdsAsync(It.Is<IReadOnlyCollection<int>>(ids => ids.Order().SequenceEqual(new[] { 11, 12 })), It.IsAny<CancellationToken>()), Times.Once);
    }

    // The reach of a variable's scope is decided by the deployment's own matcher. Pinned against it, so a reach that is reimplemented, or a
    // matcher that changes, cannot drift apart unseen: an id (exact text only), a name in any case, an unknown value, a target tag.
    [Theory]
    [InlineData(VariableScopeType.Environment, "7", true)]
    [InlineData(VariableScopeType.Environment, "07", false)]
    [InlineData(VariableScopeType.Environment, "Production", true)]
    [InlineData(VariableScopeType.Environment, "pRoDuCtIoN", true)]
    [InlineData(VariableScopeType.Environment, "Staging", false)]
    [InlineData(VariableScopeType.Machine, "12", true)]
    [InlineData(VariableScopeType.Machine, "WEB-01", true)]
    [InlineData(VariableScopeType.Machine, "db-01", false)]
    [InlineData(VariableScopeType.Role, "WebServer", true)]
    [InlineData(VariableScopeType.Role, "webserver", true)]
    [InlineData(VariableScopeType.Role, "db", false)]
    public void TheReachOfAScope_IsWhatTheDeploymentMatcherApplies(VariableScopeType type, string value, bool expected)
    {
        var context = new Squid.Core.Services.DeploymentExecution.Variables.VariableScopeContext { EnvironmentId = 7, EnvironmentName = "Production", MachineId = 12, MachineName = "web-01", Roles = Squid.Core.Services.DeploymentExecution.Filtering.DeploymentTargetFinder.ParseRoles("[\"WebServer\"]") };
        var asDeployed = Squid.Core.Services.DeploymentExecution.Variables.VariableScopeEvaluator.IsApplicable(new VariableDto { Scopes = [new VariableScopeDto { ScopeType = type, ScopeValue = value }] }, context);

        VariableScopeReach.Applies((type, value), context).ShouldBe(expected);
        asDeployed.ShouldBe(expected, "the deployment matcher changed: the reach of a scope must follow it");
    }

    [Fact]
    public void TheScopeTypesThatReachEnvironments_AreEnvironmentMachineAndTargetTag()
    {
        VariableScopeReach.ReachingTypes.ShouldBe([VariableScopeType.Environment, VariableScopeType.Machine, VariableScopeType.Role], ignoreOrder: true);
    }

    [Fact]
    public void ALifecyclePhasesEnvironments_AreReferences()
    {
        var command = new UpdateLifeCycleCommand { Id = 1, LifecyclePhase = new CreateOrUpdateLifeCycleModel { Phases = [new LifecyclePhaseModel { AutomaticDeploymentTargetIds = [4], OptionalDeploymentTargetIds = [6] }] } };

        var references = MessageScopeDeclarations.ReferencesFor(typeof(UpdateLifeCycleCommand)).SelectMany(d => MessageScopeDeclarations.ReadIds(d, command).Select(id => (d.Kind, id)));

        references.ShouldBe([(ResourceKind.Environment, 4), (ResourceKind.Environment, 6)], ignoreOrder: true);
    }
}
