using Squid.Core.Validators.Deployments.Process.Step;
using Squid.Message.Commands.Deployments.Process.Step;

namespace Squid.UnitTests.Validators.Deployments.Process.Steps;

public class DeleteDeploymentStepCommandValidatorTests
{
    private readonly DeleteDeploymentStepCommandValidator _validator = new();

    [Fact]
    public void Valid_CanonicalCommand_Passes()
    {
        var command = new DeleteDeploymentStepCommand { ProcessId = 10, Ids = [20], ProjectId = 3, RunbookId = 7 };

        _validator.Validate(command).IsValid.ShouldBeTrue();
    }

    [Fact]
    public void Valid_LegacyBulkCommandWithoutProcessId_Passes()
    {
        var command = new DeleteDeploymentStepCommand { ProcessId = null, Ids = [10, 20] };

        _validator.Validate(command).IsValid.ShouldBeTrue();
    }

    [Fact]
    public void OrdinaryDeletion_LeavingUnmatchedIdsForTheService_Passes()
    {
        _validator.Validate(new DeleteDeploymentStepCommand { Ids = [] }).IsValid.ShouldBeTrue();
        _validator.Validate(new DeleteDeploymentStepCommand { Ids = [0, 20, -1] }).IsValid.ShouldBeTrue();
        _validator.Validate(new DeleteDeploymentStepCommand { ProcessId = 10, Ids = [0] }).IsValid.ShouldBeTrue();
    }

    [Theory]
    [InlineData(null)]
    [InlineData(7)]
    public void Null_Ids_Fails(int? runbookId)
    {
        var result = _validator.Validate(new DeleteDeploymentStepCommand { RunbookId = runbookId, Ids = null });

        result.Errors.ShouldContain(e => e.PropertyName == "Ids");
    }

    [Fact]
    public void Runbook_Empty_Ids_Fails()
    {
        var result = _validator.Validate(new DeleteDeploymentStepCommand { ProcessId = 10, RunbookId = 7, Ids = [] });

        result.IsValid.ShouldBeFalse();
        result.Errors.ShouldContain(e => e.PropertyName == "Ids");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Runbook_NonPositive_IdElement_Fails(int id)
    {
        var result = _validator.Validate(new DeleteDeploymentStepCommand { ProcessId = 10, RunbookId = 7, Ids = [id] });

        result.IsValid.ShouldBeFalse();
        result.Errors.ShouldContain(e => e.PropertyName == "Ids[0]");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public void NonPositive_ProcessId_Fails(int processId)
    {
        var result = _validator.Validate(new DeleteDeploymentStepCommand { ProcessId = processId, Ids = [10] });

        result.IsValid.ShouldBeFalse();
        result.Errors.ShouldContain(e => e.PropertyName == "ProcessId");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void NonPositive_RunbookId_Fails(int runbookId)
    {
        var result = _validator.Validate(new DeleteDeploymentStepCommand { ProcessId = 10, Ids = [20], RunbookId = runbookId });

        result.IsValid.ShouldBeFalse();
        result.Errors.ShouldContain(e => e.PropertyName == "RunbookId");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void NonPositive_ProjectId_Fails(int projectId)
    {
        var result = _validator.Validate(new DeleteDeploymentStepCommand { ProcessId = 10, Ids = [20], ProjectId = projectId });

        result.IsValid.ShouldBeFalse();
        result.Errors.ShouldContain(e => e.PropertyName == "ProjectId");
    }
}
