using System.Linq;
using Squid.Core.Services.Authorization.Exceptions;
using Squid.Core.Services.Authorization.Scopes;
using Squid.Message.Attributes;
using Squid.Message.Commands.Deployments.Process.Step;
using Squid.Message.Commands.Deployments.Project;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Deployment;
using Squid.Message.Models.Deployments.Project;
using Squid.Message.Requests.Deployments.Deployment;

namespace Squid.UnitTests.Services.Authorization.Scopes;

public class MessageScopeDeclarationsTests
{
    private sealed class FlatMessage
    {
        [ResourceScope(ResourceKind.Project)]
        public int ProjectId { get; set; }

        [ResourceScope(ResourceKind.Environment)]
        public int? EnvironmentId { get; set; }

        [ResourceScope(ResourceKind.Machine)]
        public List<int> MachineIds { get; set; } = [];

        public int Unscoped { get; set; }
    }

    private sealed class InvalidMessage
    {
        [ResourceScope(ResourceKind.Project)]
        public string ProjectId { get; set; }
    }

    [Fact]
    public void Flat_ReadsScalarsNullablesAndCollections()
    {
        var message = new FlatMessage { ProjectId = 1, EnvironmentId = 2, MachineIds = [3, 4, 3] };

        var ids = Read(message);

        ids.Keys.ShouldBe(["ProjectId", "EnvironmentId", "MachineIds"], ignoreOrder: true);
        ids["ProjectId"].ShouldBe([1]);
        ids["EnvironmentId"].ShouldBe([2]);
        ids["MachineIds"].ShouldBe([3, 4]);
    }

    [Fact]
    public void Flat_ZeroNegativeAndNullIdsAreNotSupplied()
    {
        var ids = Read(new FlatMessage { ProjectId = 0, EnvironmentId = null, MachineIds = [-1, 0] });

        ids.Values.ShouldAllBe(v => v.Length == 0);
    }

    [Fact]
    public void Nested_ReadsModelProperties()
    {
        var command = new CreateProjectCommand { Project = new CreateOrUpdateProjectModel { ProjectGroupId = 7, ClonedFromProjectId = 9, SpaceId = 1 } };

        var declarations = MessageScopeDeclarations.For(typeof(CreateProjectCommand));

        declarations.Select(d => (d.Kind, d.Path)).ShouldContain((ResourceKind.ProjectGroup, "Project.ProjectGroupId"));
        Read(command)["Project.ProjectGroupId"].ShouldBe([7]);
        Read(command)["Project.ClonedFromProjectId"].ShouldBe([9]);
    }

    [Fact]
    public void Nested_NullModelReadsNothing()
    {
        Read(new CreateProjectCommand { Project = null }).Values.ShouldAllBe(v => v.Length == 0);
    }

    [Fact]
    public void Collection_ReadsEveryElement()
    {
        var command = new ReorderDeploymentStepsCommand { ProcessId = 5, StepOrders = [new StepOrderItem { StepId = 11 }, new StepOrderItem { StepId = 12 }] };

        var ids = Read(command);

        ids["ProcessId"].ShouldBe([5]);
        ids["StepOrders[].StepId"].ShouldBe([11, 12]);
    }

    [Fact]
    public void NestedPayload_OfARequest()
    {
        var request = new PreviewDeploymentRequest { DeploymentRequestPayload = new DeploymentRequestPayload { ReleaseId = 3, EnvironmentId = 4, SpecificMachineIds = [8] } };

        var declarations = MessageScopeDeclarations.For(typeof(PreviewDeploymentRequest));

        declarations.Select(d => (d.Kind, d.Path)).ShouldBe([(ResourceKind.Release, "DeploymentRequestPayload.ReleaseId"), (ResourceKind.Environment, "DeploymentRequestPayload.EnvironmentId")], ignoreOrder: true);
        Read(request)["DeploymentRequestPayload.EnvironmentId"].ShouldBe([4]);
    }

    [Fact]
    public void Discovery_IsComputedOncePerType()
    {
        MessageScopeDeclarations.For(typeof(FlatMessage)).ShouldBeSameAs(MessageScopeDeclarations.For(typeof(FlatMessage)));
    }

    [Fact]
    public void NonIdProperty_IsRejected()
    {
        var ex = Should.Throw<InvalidResourceScopeDeclarationException>(() => MessageScopeDeclarations.For(typeof(InvalidMessage)));

        ex.Path.ShouldBe("ProjectId");
    }

    private static Dictionary<string, int[]> Read(object message) => MessageScopeDeclarations.For(message.GetType()).ToDictionary(d => d.Path, d => MessageScopeDeclarations.ReadIds(d, message).ToArray());
}
