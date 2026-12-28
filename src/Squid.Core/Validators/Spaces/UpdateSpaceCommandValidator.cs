using FluentValidation;
using Squid.Message.Commands.Spaces;
using Squid.Message.Models.Deployments.Runbook;

namespace Squid.Core.Validators.Spaces;

public class UpdateSpaceCommandValidator : FluentMessageValidator<UpdateSpaceCommand>
{
    public UpdateSpaceCommandValidator()
    {
        RuleFor(c => c.DefaultRunbookRunRetentionPolicy)
            .Must(policy => policy.Mode switch
            {
                RunbookRunRetentionMode.Default or RunbookRunRetentionMode.Forever => policy.Quantity == null,
                RunbookRunRetentionMode.Runs or RunbookRunRetentionMode.Days => policy.Quantity > 0,
                _ => false
            })
            .WithMessage("Choose the default policy, keep runs forever, or enter a positive number of runs or days.")
            .When(c => c.DefaultRunbookRunRetentionPolicy != null);
    }
}
