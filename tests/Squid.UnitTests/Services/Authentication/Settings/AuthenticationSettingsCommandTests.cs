using System.Text.Json;
using Squid.Core.Validators.Authentication;
using Squid.Message.Commands.Authentication;

namespace Squid.UnitTests.Services.Authentication.Settings;

public sealed class AuthenticationSettingsCommandTests
{
    private readonly UpdateAuthenticationSettingsCommandValidator _validator = new();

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
        command.IncludedUserIds.ShouldBeNull();
        command.ExcludedUserIds.ShouldBeNull();
    }

    [Fact]
    public void IncludeAndExcludeLists_DeserializeAndValidate()
    {
        var json = """{"requireTwoFactor":false,"includedUserIds":[2,5],"excludedUserIds":[9],"operatorVerificationCode":"123456"}""";
        var command = JsonSerializer.Deserialize<UpdateAuthenticationSettingsCommand>(json, JsonSerializerOptions.Web);

        command.IncludedUserIds.ShouldBe([2, 5]);
        command.ExcludedUserIds.ShouldBe([9]);
        _validator.Validate(command).IsValid.ShouldBeTrue();
    }

    [Fact]
    public void Validator_RejectsOverlappingIncludeAndExcludeUserIds()
    {
        var result = _validator.Validate(new UpdateAuthenticationSettingsCommand
        {
            RequireTwoFactor = false,
            IncludedUserIds = [2, 3],
            ExcludedUserIds = [3, 4],
            OperatorVerificationCode = "123456"
        });

        result.IsValid.ShouldBeFalse();
        result.Errors.ShouldContain(e => e.PropertyName == nameof(UpdateAuthenticationSettingsCommand.IncludedUserIds));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public void Validator_RejectsNonPositiveUserIds(int invalidUserId)
    {
        var includeResult = _validator.Validate(new UpdateAuthenticationSettingsCommand
        {
            RequireTwoFactor = false,
            IncludedUserIds = [invalidUserId],
            OperatorVerificationCode = "123456"
        });
        includeResult.IsValid.ShouldBeFalse();

        var excludeResult = _validator.Validate(new UpdateAuthenticationSettingsCommand
        {
            RequireTwoFactor = true,
            ExcludedUserIds = [invalidUserId],
            OperatorVerificationCode = "123456"
        });
        excludeResult.IsValid.ShouldBeFalse();
    }

    [Fact]
    public void ExpectedPolicyVersion_DeserializesAndRejectsNegativeValues()
    {
        var json = """{"requireTwoFactor":false,"expectedPolicyVersion":4,"operatorVerificationCode":"123456"}""";
        var command = JsonSerializer.Deserialize<UpdateAuthenticationSettingsCommand>(json, JsonSerializerOptions.Web);

        command.ExpectedPolicyVersion.ShouldBe(4);
        _validator.Validate(command).IsValid.ShouldBeTrue();

        var negative = _validator.Validate(new UpdateAuthenticationSettingsCommand
        {
            RequireTwoFactor = false,
            ExpectedPolicyVersion = -1,
            OperatorVerificationCode = "123456"
        });
        negative.IsValid.ShouldBeFalse();
        negative.Errors.ShouldContain(e => e.PropertyName == nameof(UpdateAuthenticationSettingsCommand.ExpectedPolicyVersion));
    }
}
