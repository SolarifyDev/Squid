using System.Linq;
using Squid.Core.Validators.Account;
using Squid.Message.Commands.Account;
using Squid.Message.Enums.Account;

namespace Squid.UnitTests.Services.Account.ApiKeys;

public class CreateUserApiKeyCommandValidatorTests
{
    private readonly CreateUserApiKeyCommandValidator _validator = new();

    [Theory]
    [InlineData(null, true)]                    // not given — today's behaviour, a user key
    [InlineData(ApiKeyKind.User, true)]
    [InlineData(ApiKeyKind.AiAgent, true)]
    [InlineData(ApiKeyKind.Bootstrap, false)]   // only the install-script generator mints bootstrap keys
    [InlineData((ApiKeyKind)0, false)]
    [InlineData((ApiKeyKind)99, false)]
    public void Validate_Kind_OnlyUserOrAiAgentCanBeCreated(ApiKeyKind? kind, bool expectedValid)
    {
        var result = _validator.Validate(new CreateUserApiKeyCommand { Purpose = "ci", Kind = kind });

        result.IsValid.ShouldBe(expectedValid);
        if (!expectedValid) result.Errors.Select(e => e.PropertyName).ShouldBe([nameof(CreateUserApiKeyCommand.Kind)]);
    }
}
