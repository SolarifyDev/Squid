using Squid.Core.Validators.Account;
using Squid.Message.Commands.Account;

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
}
