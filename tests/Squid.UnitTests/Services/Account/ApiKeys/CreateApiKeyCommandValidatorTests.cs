using System.Linq;
using Squid.Core.Validators.Account;
using Squid.Message.Commands.Account;

namespace Squid.UnitTests.Services.Account.ApiKeys;

public class CreateApiKeyCommandValidatorTests
{
    private readonly CreateApiKeyCommandValidator _validator = new();

    [Theory]
    [InlineData(null, null, true, null)]                                // never expires — today's behaviour
    [InlineData(7, null, true, null)]                                   // future date
    [InlineData(null, 30, true, null)]                                  // days from now
    [InlineData(-1, null, false, nameof(CreateApiKeyCommand.ExpiresAt))]       // date in the past
    [InlineData(null, 0, false, nameof(CreateApiKeyCommand.ExpiresInDays))]    // zero days
    [InlineData(null, -5, false, nameof(CreateApiKeyCommand.ExpiresInDays))]   // negative days
    [InlineData(null, 36501, false, nameof(CreateApiKeyCommand.ExpiresInDays))] // beyond the cap
    [InlineData(7, 30, false, nameof(CreateApiKeyCommand.ExpiresAt))]          // both given
    public void Validate_ExpiryRules(int? expiresAtDaysFromNow, int? expiresInDays, bool expectedValid, string expectedProperty)
    {
        var command = new CreateApiKeyCommand
        {
            Description = "ci",
            ExpiresAt = expiresAtDaysFromNow.HasValue ? DateTimeOffset.UtcNow.AddDays(expiresAtDaysFromNow.Value) : null,
            ExpiresInDays = expiresInDays
        };

        var result = _validator.Validate(command);

        result.IsValid.ShouldBe(expectedValid);
        if (expectedProperty != null) result.Errors.Select(e => e.PropertyName).ShouldContain(expectedProperty);
    }
}
