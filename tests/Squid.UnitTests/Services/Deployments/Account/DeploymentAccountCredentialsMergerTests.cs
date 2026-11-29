using System.Linq;
using System.Text.Json;
using FluentValidation;
using Squid.Core.Services.Deployments.Account;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Account;

namespace Squid.UnitTests.Services.Deployments.Account;

public class DeploymentAccountCredentialsMergerTests
{
    private static readonly string StoredUsernamePassword = DeploymentAccountCredentialsConverter.Serialize(new UsernamePasswordCredentials { Username = "admin", Password = "stored-secret" });

    private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement;

    private static UsernamePasswordCredentials MergeUsernamePassword(string incoming, List<string> clear = null) =>
        (UsernamePasswordCredentials)DeploymentAccountCredentialsMerger.Merge(AccountType.UsernamePassword, StoredUsernamePassword, AccountType.UsernamePassword, incoming == null ? null : Json(incoming), clear);

    [Theory]
    [InlineData("""{"username":"ops"}""")]                   // secret left out
    [InlineData("""{"username":"ops","password":null}""")]   // secret sent as null
    [InlineData("""{"username":"ops","password":""}""")]     // secret sent empty (an edit form never has it)
    public void SameType_SecretNotSent_KeepsStoredSecret_AndAppliesTheRest(string incoming)
    {
        var merged = MergeUsernamePassword(incoming);

        merged.Username.ShouldBe("ops");
        merged.Password.ShouldBe("stored-secret");
    }

    [Fact]
    public void SameType_NewSecretSent_ReplacesIt()
    {
        MergeUsernamePassword("""{"password":"rotated"}""").Password.ShouldBe("rotated");
    }

    [Fact]
    public void SameType_NonSecretLeftOut_KeepsStoredValue()
    {
        MergeUsernamePassword("""{"password":"rotated"}""").Username.ShouldBe("admin");
    }

    [Fact]
    public void SameType_NonSecretSentAsNull_IsCleared()
    {
        MergeUsernamePassword("""{"username":null}""").Username.ShouldBeNull();
    }

    [Fact]
    public void NoCredentialsSent_KeepsEverything()
    {
        var merged = MergeUsernamePassword(null);

        merged.Username.ShouldBe("admin");
        merged.Password.ShouldBe("stored-secret");
    }

    [Theory]
    [InlineData("password")]
    [InlineData("Password")]
    public void ExplicitClear_EmptiesTheSecret_CaseInsensitive(string field)
    {
        MergeUsernamePassword("""{}""", new List<string> { field }).Password.ShouldBeNull();
    }

    [Fact]
    public void ExplicitClear_OfUnknownField_IsRejected_RatherThanSilentlyKeepingTheSecret()
    {
        var ex = Should.Throw<ValidationException>(() => MergeUsernamePassword("""{}""", new List<string> { "passwrod" }));

        ex.Errors.ShouldContain(e => e.PropertyName == "ClearCredentialFields" && e.ErrorMessage.Contains("passwrod"));
    }

    [Fact]
    public void TypeChange_DoesNotCarryAnyStoredValueOver()
    {
        var merged = DeploymentAccountCredentialsMerger.Merge(AccountType.UsernamePassword, StoredUsernamePassword, AccountType.Token, Json("""{"token":"new-token"}"""), null);

        merged.ShouldBeOfType<TokenCredentials>().Token.ShouldBe("new-token");
    }

    [Fact]
    public void TypeChange_WithoutTheRequiredFields_IsRejected_NamingEachMissingField()
    {
        var ex = Should.Throw<ValidationException>(() => DeploymentAccountCredentialsMerger.Merge(AccountType.Token, "{\"token\":\"t\"}", AccountType.AmazonWebServicesRoleAccount, Json("""{"accessKey":"AKIA"}"""), null));

        ex.Errors.Select(e => e.PropertyName).ShouldBe(new[] { "Credentials.secretKey", "Credentials.roleArn" }, ignoreOrder: true);
    }

    [Fact]
    public void TypeChange_DoesNotRequireOptionalFields()
    {
        var merged = DeploymentAccountCredentialsMerger.Merge(AccountType.Token, "{\"token\":\"t\"}", AccountType.SshKeyPair, Json("""{"username":"u","privateKeyFile":"KEY"}"""), null);

        merged.ShouldBeOfType<SshKeyPairCredentials>().PrivateKeyPassphrase.ShouldBeNull();
    }

    [Fact]
    public void StoredCredentialsMissing_SameType_StartsEmpty_AndAppliesWhatIsSent()
    {
        var merged = DeploymentAccountCredentialsMerger.Merge(AccountType.Token, null, AccountType.Token, Json("""{"token":"first"}"""), null);

        merged.ShouldBeOfType<TokenCredentials>().Token.ShouldBe("first");
    }

    [Fact]
    public void UnknownIncomingField_IsIgnored()
    {
        MergeUsernamePassword("""{"nonsense":"x"}""").Username.ShouldBe("admin");
    }

    [Fact]
    public void AwsRole_PartialEdit_KeepsSecretKeyAndExternalId()
    {
        var stored = DeploymentAccountCredentialsConverter.Serialize(new AwsRoleCredentials { AccessKey = "AKIA", SecretKey = "sk", RoleArn = "arn:old", ExternalId = "ext" });

        var merged = (AwsRoleCredentials)DeploymentAccountCredentialsMerger.Merge(AccountType.AmazonWebServicesRoleAccount, stored, AccountType.AmazonWebServicesRoleAccount, Json("""{"roleArn":"arn:new","secretKey":"","externalId":null}"""), null);

        merged.RoleArn.ShouldBe("arn:new");
        merged.SecretKey.ShouldBe("sk");
        merged.ExternalId.ShouldBe("ext");
    }
}
