using Squid.Core.Services.Authentication.TwoFactor.Exceptions;
using Squid.Core.Validators.Account;
using Squid.Core.Validators.Authentication;
using Squid.Message.Commands.Account;
using Squid.Message.Commands.Authentication;

namespace Squid.UnitTests.Services.Authentication.TwoFactor;

public class CompletePasswordChangeChallengeCommandValidatorTests
{
    private readonly CompletePasswordChangeChallengeCommandValidator _validator = new();

    [Theory]
    [InlineData(null, "New password is required")]
    [InlineData("", "New password is required")]
    [InlineData("      ", "New password is required")]
    [InlineData("aB5!x", "New password must be at least 6 characters")]
    public void InvalidPassword_ReturnsOneFieldError(string password, string expectedMessage)
    {
        var result = _validator.Validate(new CompletePasswordChangeChallengeCommand
        {
            ChallengeToken = "challenge",
            NewPassword = password
        });

        var error = result.Errors.ShouldHaveSingleItem();
        error.PropertyName.ShouldBe(nameof(CompletePasswordChangeChallengeCommand.NewPassword));
        error.ErrorMessage.ShouldBe(expectedMessage);
    }

    [Theory]
    [InlineData("abc123")]
    [InlineData("LongerPassword123!")]
    public void PasswordAtOrAboveMinimumLength_IsAccepted(string password)
    {
        var result = _validator.Validate(new CompletePasswordChangeChallengeCommand
        {
            ChallengeToken = "challenge",
            NewPassword = password
        });

        result.IsValid.ShouldBeTrue();
    }

    [Fact]
    public void MissingOrOversizedChallengeTokenOrPassword_IsRejected()
    {
        _validator.Validate(new CompletePasswordChangeChallengeCommand { ChallengeToken = " ", NewPassword = "Valid123!" }).IsValid.ShouldBeFalse();
        _validator.Validate(new CompletePasswordChangeChallengeCommand { ChallengeToken = new string('a', 129), NewPassword = "Valid123!" }).IsValid.ShouldBeFalse();
        _validator.Validate(new CompletePasswordChangeChallengeCommand { ChallengeToken = "challenge", NewPassword = new string('p', 1025) }).IsValid.ShouldBeFalse();
    }

    [Fact]
    public void MfaCommandValidators_EnforceRequiredBoundsAndXorRules()
    {
        new StartMfaEnrollmentCommandValidator().Validate(new StartMfaEnrollmentCommand { ChallengeToken = "", FactorType = "totp" }).IsValid.ShouldBeFalse();
        new StartMfaEnrollmentCommandValidator().Validate(new StartMfaEnrollmentCommand { ChallengeToken = "tok", FactorType = "bad\nfactor" }).IsValid.ShouldBeFalse();
        new StartMfaEnrollmentCommandValidator().Validate(new StartMfaEnrollmentCommand { ChallengeToken = "tok", FactorType = "totp" }).IsValid.ShouldBeTrue();

        new ConfirmMfaEnrollmentCommandValidator().Validate(new ConfirmMfaEnrollmentCommand { ChallengeToken = "tok", Code = " " }).IsValid.ShouldBeFalse();
        new ConfirmMfaEnrollmentCommandValidator().Validate(new ConfirmMfaEnrollmentCommand { ChallengeToken = "tok", Code = new string('1', 33) }).IsValid.ShouldBeFalse();
        new ConfirmMfaEnrollmentCommandValidator().Validate(new ConfirmMfaEnrollmentCommand { ChallengeToken = "tok", Code = "123456" }).IsValid.ShouldBeTrue();

        var verifyValidator = new VerifyMfaChallengeCommandValidator();
        verifyValidator.Validate(new VerifyMfaChallengeCommand { ChallengeToken = "tok" }).IsValid.ShouldBeFalse();
        verifyValidator.Validate(new VerifyMfaChallengeCommand { ChallengeToken = "tok", Code = "123456", RecoveryCode = "ABCD-1234" }).IsValid.ShouldBeFalse();
        verifyValidator.Validate(new VerifyMfaChallengeCommand { ChallengeToken = "tok", Code = "123456" }).IsValid.ShouldBeTrue();
        verifyValidator.Validate(new VerifyMfaChallengeCommand { ChallengeToken = "tok", RecoveryCode = "ABCD-EFGH-IJKL-MNOP" }).IsValid.ShouldBeTrue();
        verifyValidator.Validate(new VerifyMfaChallengeCommand { ChallengeToken = "tok", RecoveryCode = new string('R', 65) }).IsValid.ShouldBeFalse();

        new StartSelfMfaEnrollmentCommandValidator().Validate(new StartSelfMfaEnrollmentCommand { FactorType = "totp" }).IsValid.ShouldBeTrue();
        new StartSelfMfaEnrollmentCommandValidator().Validate(new StartSelfMfaEnrollmentCommand { FactorType = "bad\r\nheader" }).IsValid.ShouldBeFalse();

        new ConfirmSelfMfaEnrollmentCommandValidator().Validate(new ConfirmSelfMfaEnrollmentCommand { Code = "" }).IsValid.ShouldBeFalse();
        new ConfirmSelfMfaEnrollmentCommandValidator().Validate(new ConfirmSelfMfaEnrollmentCommand { Code = "123456" }).IsValid.ShouldBeTrue();

        new DisableSelfMfaCommandValidator().Validate(new DisableSelfMfaCommand { CurrentPassword = "", Code = "123456" }).IsValid.ShouldBeFalse();
        new DisableSelfMfaCommandValidator().Validate(new DisableSelfMfaCommand { CurrentPassword = "pass", Code = "" }).IsValid.ShouldBeFalse();
        new DisableSelfMfaCommandValidator().Validate(new DisableSelfMfaCommand { CurrentPassword = "pass", Code = "123456" }).IsValid.ShouldBeTrue();

        new RotateMfaRecoveryCodesCommandValidator().Validate(new RotateMfaRecoveryCodesCommand { CurrentPassword = "pass", Code = "123456" }).IsValid.ShouldBeTrue();
        new RotateMfaRecoveryCodesCommandValidator().Validate(new RotateMfaRecoveryCodesCommand { CurrentPassword = "pass", Code = "" }).IsValid.ShouldBeFalse();

        new ResetUserMfaCommandValidator().Validate(new ResetUserMfaCommand { UserId = 0, OperatorVerificationCode = "123456" }).IsValid.ShouldBeFalse();
        new ResetUserMfaCommandValidator().Validate(new ResetUserMfaCommand { UserId = 2, OperatorVerificationCode = "" }).IsValid.ShouldBeFalse();
        new ResetUserMfaCommandValidator().Validate(new ResetUserMfaCommand { UserId = 2, OperatorVerificationCode = "123456" }).IsValid.ShouldBeTrue();

        new UpdateAuthenticationSettingsCommandValidator().Validate(new UpdateAuthenticationSettingsCommand { RequireTwoFactor = true, OperatorVerificationCode = "" }).IsValid.ShouldBeFalse();
        new UpdateAuthenticationSettingsCommandValidator().Validate(new UpdateAuthenticationSettingsCommand { RequireTwoFactor = true, OperatorVerificationCode = "123456" }).IsValid.ShouldBeTrue();
        new UpdateAuthenticationSettingsCommandValidator().Validate(new UpdateAuthenticationSettingsCommand { RequireTwoFactor = true, OperatorVerificationCode = "123456", ExpectedPolicyVersion = 0 }).IsValid.ShouldBeTrue();
        new UpdateAuthenticationSettingsCommandValidator().Validate(new UpdateAuthenticationSettingsCommand { RequireTwoFactor = true, OperatorVerificationCode = "123456", ExpectedPolicyVersion = -1 }).IsValid.ShouldBeFalse();
    }

    [Fact]
    public void MfaUnsupportedFactorException_SanitizesAndTruncatesFactorType()
    {
        var ex = new MfaUnsupportedFactorException("bad\r\n" + new string('x', 80));

        ex.Message.ShouldNotContain("\r");
        ex.Message.ShouldNotContain("\n");
        ex.Message.Length.ShouldBeLessThan(90);
    }
}
