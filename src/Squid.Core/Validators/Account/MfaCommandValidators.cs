using FluentValidation;
using Squid.Message.Commands.Account;

namespace Squid.Core.Validators.Account;

internal static class MfaValidationLimits
{
    public const int MaxChallengeTokenLength = 128;
    public const int MaxVerificationCodeLength = 32;
    public const int MaxRecoveryCodeLength = 64;
    public const int MaxFactorTypeLength = 32;
    public const int MaxPasswordLength = 1024;
    public const string FactorTypePattern = "^[a-zA-Z0-9_-]+$";
}

public class StartMfaEnrollmentCommandValidator : FluentMessageValidator<StartMfaEnrollmentCommand>
{
    public StartMfaEnrollmentCommandValidator()
    {
        RuleFor(c => c.ChallengeToken)
            .Cascade(CascadeMode.Stop)
            .Must(token => !string.IsNullOrWhiteSpace(token))
            .WithMessage("Challenge token is required")
            .MaximumLength(MfaValidationLimits.MaxChallengeTokenLength)
            .WithMessage($"Challenge token must not exceed {MfaValidationLimits.MaxChallengeTokenLength} characters");

        RuleFor(c => c.FactorType)
            .Cascade(CascadeMode.Stop)
            .MaximumLength(MfaValidationLimits.MaxFactorTypeLength)
            .WithMessage($"Factor type must not exceed {MfaValidationLimits.MaxFactorTypeLength} characters")
            .Matches(MfaValidationLimits.FactorTypePattern)
            .WithMessage("Factor type contains invalid characters")
            .When(c => !string.IsNullOrWhiteSpace(c.FactorType));
    }
}

public class ConfirmMfaEnrollmentCommandValidator : FluentMessageValidator<ConfirmMfaEnrollmentCommand>
{
    public ConfirmMfaEnrollmentCommandValidator()
    {
        RuleFor(c => c.ChallengeToken)
            .Cascade(CascadeMode.Stop)
            .Must(token => !string.IsNullOrWhiteSpace(token))
            .WithMessage("Challenge token is required")
            .MaximumLength(MfaValidationLimits.MaxChallengeTokenLength)
            .WithMessage($"Challenge token must not exceed {MfaValidationLimits.MaxChallengeTokenLength} characters");

        RuleFor(c => c.Code)
            .Cascade(CascadeMode.Stop)
            .Must(code => !string.IsNullOrWhiteSpace(code))
            .WithMessage("Verification code is required")
            .MaximumLength(MfaValidationLimits.MaxVerificationCodeLength)
            .WithMessage($"Verification code must not exceed {MfaValidationLimits.MaxVerificationCodeLength} characters");
    }
}

public class VerifyMfaChallengeCommandValidator : FluentMessageValidator<VerifyMfaChallengeCommand>
{
    public VerifyMfaChallengeCommandValidator()
    {
        RuleFor(c => c.ChallengeToken)
            .Cascade(CascadeMode.Stop)
            .Must(token => !string.IsNullOrWhiteSpace(token))
            .WithMessage("Challenge token is required")
            .MaximumLength(MfaValidationLimits.MaxChallengeTokenLength)
            .WithMessage($"Challenge token must not exceed {MfaValidationLimits.MaxChallengeTokenLength} characters");

        RuleFor(c => c.Code)
            .MaximumLength(MfaValidationLimits.MaxVerificationCodeLength)
            .WithMessage($"Verification code must not exceed {MfaValidationLimits.MaxVerificationCodeLength} characters")
            .When(c => !string.IsNullOrEmpty(c.Code));

        RuleFor(c => c.RecoveryCode)
            .MaximumLength(MfaValidationLimits.MaxRecoveryCodeLength)
            .WithMessage($"Recovery code must not exceed {MfaValidationLimits.MaxRecoveryCodeLength} characters")
            .When(c => !string.IsNullOrEmpty(c.RecoveryCode));

        RuleFor(c => c)
            .Must(c => !string.IsNullOrWhiteSpace(c.Code) != !string.IsNullOrWhiteSpace(c.RecoveryCode))
            .WithName(nameof(VerifyMfaChallengeCommand.Code))
            .WithMessage("Provide either a verification code or a recovery code");
    }
}

public class StartSelfMfaEnrollmentCommandValidator : FluentMessageValidator<StartSelfMfaEnrollmentCommand>
{
    public StartSelfMfaEnrollmentCommandValidator()
    {
        RuleFor(c => c.CurrentPassword)
            .Cascade(CascadeMode.Stop)
            .Must(password => !string.IsNullOrWhiteSpace(password))
            .WithMessage("Current password is required")
            .MaximumLength(MfaValidationLimits.MaxPasswordLength)
            .WithMessage($"Current password must not exceed {MfaValidationLimits.MaxPasswordLength} characters");

        RuleFor(c => c.FactorType)
            .Cascade(CascadeMode.Stop)
            .MaximumLength(MfaValidationLimits.MaxFactorTypeLength)
            .WithMessage($"Factor type must not exceed {MfaValidationLimits.MaxFactorTypeLength} characters")
            .Matches(MfaValidationLimits.FactorTypePattern)
            .WithMessage("Factor type contains invalid characters")
            .When(c => !string.IsNullOrWhiteSpace(c.FactorType));
    }
}

public class ConfirmSelfMfaEnrollmentCommandValidator : FluentMessageValidator<ConfirmSelfMfaEnrollmentCommand>
{
    public ConfirmSelfMfaEnrollmentCommandValidator()
    {
        RuleFor(c => c.Code)
            .Cascade(CascadeMode.Stop)
            .Must(code => !string.IsNullOrWhiteSpace(code))
            .WithMessage("Verification code is required")
            .MaximumLength(MfaValidationLimits.MaxVerificationCodeLength)
            .WithMessage($"Verification code must not exceed {MfaValidationLimits.MaxVerificationCodeLength} characters");
    }
}

public class DisableSelfMfaCommandValidator : FluentMessageValidator<DisableSelfMfaCommand>
{
    public DisableSelfMfaCommandValidator()
    {
        RuleFor(c => c.CurrentPassword)
            .Cascade(CascadeMode.Stop)
            .Must(password => !string.IsNullOrWhiteSpace(password))
            .WithMessage("Current password is required")
            .MaximumLength(MfaValidationLimits.MaxPasswordLength)
            .WithMessage($"Current password must not exceed {MfaValidationLimits.MaxPasswordLength} characters");

        RuleFor(c => c.Code)
            .Cascade(CascadeMode.Stop)
            .Must(code => !string.IsNullOrWhiteSpace(code))
            .WithMessage("Verification code is required")
            .MaximumLength(MfaValidationLimits.MaxVerificationCodeLength)
            .WithMessage($"Verification code must not exceed {MfaValidationLimits.MaxVerificationCodeLength} characters");
    }
}

public class RotateMfaRecoveryCodesCommandValidator : FluentMessageValidator<RotateMfaRecoveryCodesCommand>
{
    public RotateMfaRecoveryCodesCommandValidator()
    {
        RuleFor(c => c.CurrentPassword)
            .Cascade(CascadeMode.Stop)
            .Must(password => !string.IsNullOrWhiteSpace(password))
            .WithMessage("Current password is required")
            .MaximumLength(MfaValidationLimits.MaxPasswordLength)
            .WithMessage($"Current password must not exceed {MfaValidationLimits.MaxPasswordLength} characters");

        RuleFor(c => c.Code)
            .Cascade(CascadeMode.Stop)
            .Must(code => !string.IsNullOrWhiteSpace(code))
            .WithMessage("Verification code is required")
            .MaximumLength(MfaValidationLimits.MaxVerificationCodeLength)
            .WithMessage($"Verification code must not exceed {MfaValidationLimits.MaxVerificationCodeLength} characters");
    }
}

public class ResetUserMfaCommandValidator : FluentMessageValidator<ResetUserMfaCommand>
{
    public ResetUserMfaCommandValidator()
    {
        RuleFor(c => c.UserId)
            .GreaterThan(0)
            .WithMessage("Target user ID must be a positive integer");

        RuleFor(c => c.OperatorVerificationCode)
            .Cascade(CascadeMode.Stop)
            .Must(code => !string.IsNullOrWhiteSpace(code))
            .WithMessage("Operator verification code is required")
            .MaximumLength(MfaValidationLimits.MaxVerificationCodeLength)
            .WithMessage($"Operator verification code must not exceed {MfaValidationLimits.MaxVerificationCodeLength} characters");
    }
}
