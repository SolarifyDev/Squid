using System.Text.Json;
using Squid.Message.Commands.Authentication;

namespace Squid.UnitTests.Services.Authentication.Settings;

public sealed class AuthenticationSettingsCommandTests
{
    [Theory]
    [InlineData("""{"operatorVerificationCode":"123456"}""")]
    [InlineData("""{"requireTwoFactor":null,"operatorVerificationCode":"123456"}""")]
    public void MissingOrNullPolicySwitch_IsRejected(string json)
    {
        Should.Throw<JsonException>(() => JsonSerializer.Deserialize<UpdateAuthenticationSettingsCommand>(json, JsonSerializerOptions.Web));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ExplicitPolicySwitch_IsAccepted(bool requireTwoFactor)
    {
        var json = JsonSerializer.Serialize(new { requireTwoFactor, operatorVerificationCode = "123456" });
        var command = JsonSerializer.Deserialize<UpdateAuthenticationSettingsCommand>(json, JsonSerializerOptions.Web);

        command.RequireTwoFactor.ShouldBe(requireTwoFactor);
    }
}
