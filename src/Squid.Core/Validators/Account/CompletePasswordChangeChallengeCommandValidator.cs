using FluentValidation;
using Squid.Message.Commands.Account;
using Squid.Message.Constants;

namespace Squid.Core.Validators.Account;

public class CompletePasswordChangeChallengeCommandValidator : FluentMessageValidator<CompletePasswordChangeChallengeCommand>
{
    public CompletePasswordChangeChallengeCommandValidator()
    {
        RuleFor(c => c.ChallengeToken)
            .Cascade(CascadeMode.Stop)
            .Must(token => !string.IsNullOrWhiteSpace(token))
            .WithMessage("Challenge token is required")
            .MaximumLength(MfaValidationLimits.MaxChallengeTokenLength)
            .WithMessage($"Challenge token must not exceed {MfaValidationLimits.MaxChallengeTokenLength} characters");

        RuleFor(c => c.NewPassword)
            .Cascade(CascadeMode.Stop)
            .Must(password => !string.IsNullOrWhiteSpace(password))
            .WithMessage("New password is required")
            .MinimumLength(PasswordPolicy.MinimumLength)
            .WithMessage($"New password must be at least {PasswordPolicy.MinimumLength} characters")
            .MaximumLength(MfaValidationLimits.MaxPasswordLength)
            .WithMessage($"New password must not exceed {MfaValidationLimits.MaxPasswordLength} characters");
    }
}
