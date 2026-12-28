using FluentValidation;
using Squid.Core.Validators.Account;
using Squid.Message.Commands.Authentication;

namespace Squid.Core.Validators.Authentication;

public class UpdateAuthenticationSettingsCommandValidator : FluentMessageValidator<UpdateAuthenticationSettingsCommand>
{
    public UpdateAuthenticationSettingsCommandValidator()
    {
        RuleFor(c => c.OperatorVerificationCode)
            .Cascade(CascadeMode.Stop)
            .Must(code => !string.IsNullOrWhiteSpace(code))
            .WithMessage("Operator verification code is required")
            .MaximumLength(MfaValidationLimits.MaxVerificationCodeLength)
            .WithMessage($"Operator verification code must not exceed {MfaValidationLimits.MaxVerificationCodeLength} characters");

        RuleFor(c => c.ExpectedPolicyVersion)
            .GreaterThanOrEqualTo(0)
            .WithMessage("Expected policy version must be non-negative")
            .When(c => c.ExpectedPolicyVersion.HasValue);
    }
}
