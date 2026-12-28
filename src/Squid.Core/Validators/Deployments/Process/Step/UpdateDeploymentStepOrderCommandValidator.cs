using FluentValidation;
using Squid.Message.Commands.Deployments.Process.Step;

namespace Squid.Core.Validators.Deployments.Process.Step;

public class UpdateDeploymentStepOrderCommandValidator : FluentMessageValidator<UpdateDeploymentStepOrderCommand>
{
    public UpdateDeploymentStepOrderCommandValidator()
    {
        RuleFor(c => c.ProcessId).GreaterThan(0);
        RuleFor(c => c.RunbookId).GreaterThan(0).When(c => c.RunbookId.HasValue);

        RuleForEach(c => c.StepOrders).NotNull();

        // Ordinary deployment processes normalize positions in the service, including ties and zero-based orders.
        When(c => c.RunbookId.HasValue, () =>
        {
            RuleFor(c => c.StepOrders).NotEmpty();

            RuleForEach(c => c.StepOrders).ChildRules(item =>
            {
                item.RuleFor(i => i.StepId).GreaterThan(0);
                item.RuleFor(i => i.StepOrder).GreaterThan(0);
            });

            RuleFor(c => c.StepOrders)
                .Must(items => items.DistinctBy(i => i?.StepId).Count() == items.Count)
                .WithMessage("Duplicate StepId detected")
                .Must(items => items.DistinctBy(i => i?.StepOrder).Count() == items.Count)
                .WithMessage("Duplicate StepOrder detected")
                .When(c => c.StepOrders is { Count: > 1 });
        }).Otherwise(() => RuleFor(c => c.StepOrders).NotNull());
    }
}
