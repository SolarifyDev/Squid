using FluentValidation;
using Squid.Message.Commands.Plans;

namespace Squid.Core.Validators.Plans;

public class RejectPlanCommandValidator : FluentMessageValidator<RejectPlanCommand>
{
    public RejectPlanCommandValidator()
    {
        RuleFor(c => c.PlanId).NotEmpty().MaximumLength(64);
    }
}
