using FluentValidation;
using Squid.Message.Commands.Account;

namespace Squid.Core.Validators.Account;

public class CompletePasswordChangeChallengeCommandValidator : FluentMessageValidator<CompletePasswordChangeChallengeCommand>
{
    public CompletePasswordChangeChallengeCommandValidator()
    {
        RuleFor(c => c.NewPassword)
            .Cascade(CascadeMode.Stop)
            .Must(password => !string.IsNullOrWhiteSpace(password))
            .WithMessage("New password is required")
            .MinimumLength(CompletePasswordChangeChallengeCommand.MinimumPasswordLength)
            .WithMessage($"New password must be at least {CompletePasswordChangeChallengeCommand.MinimumPasswordLength} characters");
    }
}
