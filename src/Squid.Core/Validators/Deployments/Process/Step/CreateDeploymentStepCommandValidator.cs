using FluentValidation;
using Squid.Core.Services.Deployments.Process.Action;
using Squid.Message.Commands.Deployments.Process.Step;
using Squid.Message.Response;

namespace Squid.Core.Validators.Deployments.Process.Step;

public class CreateDeploymentStepCommandValidator : FluentMessageValidator<CreateDeploymentStepCommand>
{
    public CreateDeploymentStepCommandValidator(IDeploymentActionSpecCheck actionSpecCheck)
    {
        RuleFor(c => c.ProcessId).GreaterThan(0);
        RuleFor(c => c.RunbookId).GreaterThan(0).When(c => c.RunbookId.HasValue);
        RuleFor(c => c.ProjectId).GreaterThan(0).When(c => c.ProjectId.HasValue);

        RuleFor(c => c.Step).NotNull();

        RuleFor(c => c.Step.Name).NotEmpty().MaximumLength(200)
            .When(c => c.Step != null);

        RuleForEach(c => c.Step.Actions).ChildRules(action =>
        {
            action.RuleFor(a => a.ActionType).NotEmpty();
        }).When(c => c.Step != null);

        // An AI agent's own actions must match their types' specs; anything else is saved with warnings (the service). An update's spec check
        // runs in the service and its plan previewer, since it tolerates what the stored step already had.
        RuleFor(c => c.Step.Actions).Custom((actions, context) => AddFailures(actionSpecCheck.AgentErrors(context.InstanceToValidate, actions, "Step.Actions"), context)).When(c => c.Step?.Actions != null);
    }

    private static void AddFailures(IEnumerable<SquidFieldError> errors, ValidationContext<CreateDeploymentStepCommand> context)
    {
        foreach (var error in errors) context.AddFailure(error.Field, error.Message);
    }
}
