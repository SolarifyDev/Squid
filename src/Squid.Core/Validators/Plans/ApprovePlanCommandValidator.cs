using FluentValidation;
using Squid.Message.Commands.Plans;

namespace Squid.Core.Validators.Plans;

public class ApprovePlanCommandValidator : FluentMessageValidator<ApprovePlanCommand>
{
    public ApprovePlanCommandValidator()
    {
        RuleFor(c => c.PlanId).NotEmpty().MaximumLength(64);
    }
}
