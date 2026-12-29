using FluentValidation;
using Squid.Message.Commands.Spaces;
using Squid.Message.Models.Deployments.Runbook;

namespace Squid.Core.Validators.Spaces;

public class SaveAppRunRetentionCommandValidator : FluentMessageValidator<SaveAppRunRetentionCommand>
{
    public SaveAppRunRetentionCommandValidator()
    {
        RuleFor(c => c.Mode).NotNull().IsInEnum();
        RuleFor(c => c.Quantity).Null().When(c => c.Mode is RunbookRunRetentionMode.Default or RunbookRunRetentionMode.Forever);
        RuleFor(c => c.Quantity).NotNull().GreaterThan(0).When(c => c.Mode is RunbookRunRetentionMode.Runs or RunbookRunRetentionMode.Days);
    }
}
