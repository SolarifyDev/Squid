using Squid.Core.Validators.Deployments.Process.Step;
using Squid.Message.Commands.Deployments.Process.Step;

namespace Squid.UnitTests.Validators.Deployments.Process.Steps;

public class ReorderDeploymentStepsCommandValidatorTests
{
    private readonly ReorderDeploymentStepsCommandValidator _validator = new();

    [Fact]
    public void Valid_Command_Passes()
    {
        var command = ValidCommand();

        var result = _validator.Validate(command);

        result.IsValid.ShouldBeTrue();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Invalid_ProcessId_Fails(int processId)
    {
        var command = ValidCommand();
        command.ProcessId = processId;

        var result = _validator.Validate(command);

        result.IsValid.ShouldBeFalse();
        result.Errors.ShouldContain(e => e.PropertyName == "ProcessId");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Invalid_RunbookId_Fails(int runbookId)
    {
        var command = ValidCommand();
        command.RunbookId = runbookId;

        var result = _validator.Validate(command);

        result.IsValid.ShouldBeFalse();
        result.Errors.ShouldContain(e => e.PropertyName == "RunbookId");
    }

    [Theory]
    [InlineData(null)]
    [InlineData(1)]
    public void Valid_RunbookId_Passes(int? runbookId)
    {
        var command = ValidCommand();
        command.RunbookId = runbookId;

        var result = _validator.Validate(command);

        result.IsValid.ShouldBeTrue();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Invalid_ProjectId_Fails(int projectId)
    {
        var command = ValidCommand();
        command.ProjectId = projectId;

        var result = _validator.Validate(command);

        result.IsValid.ShouldBeFalse();
        result.Errors.ShouldContain(e => e.PropertyName == "ProjectId");
    }

    [Theory]
    [InlineData(null)]
    [InlineData(1)]
    public void Valid_ProjectId_Passes(int? projectId)
    {
        var command = ValidCommand();
        command.ProjectId = projectId;

        var result = _validator.Validate(command);

        result.IsValid.ShouldBeTrue();
    }

    [Fact]
    public void Empty_StepOrders_Fails()
    {
        var command = ValidCommand();
        command.StepOrders.Clear();

        var result = _validator.Validate(command);

        result.IsValid.ShouldBeFalse();
        result.Errors.ShouldContain(e => e.PropertyName == "StepOrders");
    }

    [Fact]
    public void Duplicate_StepId_Fails()
    {
        var command = ValidCommand();
        command.StepOrders =
        [
            new StepOrderItem { StepId = 1, StepOrder = 1 },
            new StepOrderItem { StepId = 1, StepOrder = 2 }
        ];

        var result = _validator.Validate(command);

        result.IsValid.ShouldBeFalse();
        result.Errors.ShouldContain(e => e.PropertyName == "StepOrders");
    }

    [Fact]
    public void Duplicate_StepOrder_Fails()
    {
        var command = ValidCommand();
        command.StepOrders =
        [
            new StepOrderItem { StepId = 1, StepOrder = 1 },
            new StepOrderItem { StepId = 2, StepOrder = 1 }
        ];

        var result = _validator.Validate(command);

        result.IsValid.ShouldBeFalse();
        result.Errors.ShouldContain(e => e.PropertyName == "StepOrders");
    }

    private static ReorderDeploymentStepsCommand ValidCommand() => new()
    {
        ProcessId = 1,
        StepOrders =
        [
            new StepOrderItem { StepId = 1, StepOrder = 1 },
            new StepOrderItem { StepId = 2, StepOrder = 2 }
        ]
    };
}
