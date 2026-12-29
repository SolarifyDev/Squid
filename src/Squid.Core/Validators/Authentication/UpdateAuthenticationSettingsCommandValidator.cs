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

        RuleForEach(c => c.IncludedUserIds)
            .GreaterThan(0)
            .WithMessage("Included user IDs must be positive integers")
            .When(c => c.IncludedUserIds != null);

        RuleForEach(c => c.ExcludedUserIds)
            .GreaterThan(0)
            .WithMessage("Excluded user IDs must be positive integers")
            .When(c => c.ExcludedUserIds != null);

        RuleFor(c => c)
            .Must(c => !HasOverlap(c.IncludedUserIds, c.ExcludedUserIds))
            .WithName(nameof(UpdateAuthenticationSettingsCommand.IncludedUserIds))
            .WithMessage("A user cannot be in both IncludedUserIds and ExcludedUserIds")
            .When(c => c.IncludedUserIds != null && c.ExcludedUserIds != null);

        RuleFor(c => c.ExpectedPolicyVersion)
            .GreaterThanOrEqualTo(0)
            .WithMessage("Expected policy version must be non-negative")
            .When(c => c.ExpectedPolicyVersion.HasValue);
    }

    private static bool HasOverlap(List<int> includedUserIds, List<int> excludedUserIds)
    {
        if (includedUserIds.Count == 0 || excludedUserIds.Count == 0)
            return false;

        var excluded = new HashSet<int>(excludedUserIds);
        return includedUserIds.Any(excluded.Contains);
    }
}
