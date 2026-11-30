using System.Linq;
using System.Reflection;
using System.Text.Json;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Deployments.Account;
using Squid.Core.Services.Deployments.Account.Testing;
using Squid.Core.Services.Deployments.Usage;
using Squid.Core.Services.Machines.Connectivity;
using Squid.Core.Settings.Machines;
using Squid.Message.Attributes;
using Squid.Message.Commands.Deployments.Account;
using Squid.Message.Enums;
using Squid.Message.Models.Connectivity;
using Squid.Message.Models.Deployments.Account;

namespace Squid.UnitTests.Services.Deployments.Account;

/// <summary>
/// Whitespace pasted around an AWS key (or another fixed-alphabet ID) makes it silently invalid. It is removed from the
/// fields marked <see cref="TrimmedFieldAttribute"/> when credentials are read (every use, and an account already stored
/// with it) and when an edit sets them; passwords, tokens, certificates and private keys keep their exact bytes.
/// </summary>
public class CredentialFieldTrimmingTests
{
    private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement;

    [Theory]
    [InlineData(" AKIAX", "AKIAX")]
    [InlineData("AKIAX ", "AKIAX")]
    [InlineData("\tAKIAX\r\n", "AKIAX")]
    [InlineData("\u00A0AKIAX\u00A0", "AKIAX")]
    [InlineData("\u200BAKIAX\uFEFF", "AKIAX")]
    [InlineData("\u2003 \nAKIAX\u3000", "AKIAX")]
    [InlineData("AKIA X", "AKIA X")]
    [InlineData("   ", "")]
    [InlineData("", "")]
    [InlineData(null, null)]
    public void Trim_RemovesLeadingAndTrailingWhitespace_OnlyAroundTheValue(string value, string expected)
    {
        CredentialFieldTrimming.Trim(value).ShouldBe(expected);
    }

    // The fields marked: identifiers and keys of a fixed alphabet only, never a password, token, certificate or private key.
    [Fact]
    public void TrimmedFields_AreExactlyTheIdsKeysAndArns()
    {
        var marked = typeof(AwsCredentials).Assembly.GetTypes().Where(t => t.Namespace == typeof(AwsCredentials).Namespace).SelectMany(t => t.GetProperties().Where(p => p.IsDefined(typeof(TrimmedFieldAttribute))).Select(p => $"{t.Name}.{p.Name}")).OrderBy(n => n).ToList();

        marked.ShouldBe(new[]
        {
            "AwsCredentials.AccessKey", "AwsCredentials.SecretKey",
            "AwsOidcCredentials.RoleArn",
            "AwsRoleCredentials.AccessKey", "AwsRoleCredentials.ExternalId", "AwsRoleCredentials.RoleArn", "AwsRoleCredentials.SecretKey", "AwsRoleCredentials.SessionDuration",
            "AzureOidcCredentials.ClientId", "AzureOidcCredentials.SubscriptionNumber", "AzureOidcCredentials.TenantId",
            "AzureServicePrincipalCredentials.ClientId", "AzureServicePrincipalCredentials.SubscriptionNumber", "AzureServicePrincipalCredentials.TenantId"
        });
    }

    [Fact]
    public void Deserialize_StoredWithWhitespace_IsUsedTrimmed()
    {
        var aws = (AwsRoleCredentials)DeploymentAccountCredentialsConverter.Deserialize(AccountType.AmazonWebServicesRoleAccount, """{"accessKey":" AKIAQWERTY\n","secretKey":"\tsecret\r\n","roleArn":"arn:aws:iam::1:role/r ","sessionDuration":" 900","externalId":"ext\u00A0"}""");

        (aws.AccessKey, aws.SecretKey, aws.RoleArn, aws.SessionDuration, aws.ExternalId).ShouldBe(("AKIAQWERTY", "secret", "arn:aws:iam::1:role/r", "900", "ext"));
    }

    [Fact]
    public void Deserialize_FromAJsonElement_IsTrimmedToo()
    {
        var aws = (AwsCredentials)DeploymentAccountCredentialsConverter.Deserialize(AccountType.AmazonWebServicesAccount, Json("""{"accessKey":" AKIAQWERTY ","secretKey":"secret\n"}"""));

        (aws.AccessKey, aws.SecretKey).ShouldBe(("AKIAQWERTY", "secret"));
    }

    [Theory]
    [InlineData(AccountType.UsernamePassword, """{"username":"admin","password":" pass word "}""")]
    [InlineData(AccountType.Token, """{"token":" eyJ.token\n"}""")]
    [InlineData(AccountType.AmazonWebServicesOidcAccount, """{"roleArn":"arn:aws:iam::1:role/r","webIdentityToken":" eyJ.jwt\n"}""")]
    [InlineData(AccountType.ClientCertificate, """{"clientCertificateData":"-----BEGIN CERTIFICATE-----\nMII\n-----END CERTIFICATE-----\n","clientCertificateKeyData":" key "}""")]
    [InlineData(AccountType.AzureServicePrincipal, """{"clientId":"c","tenantId":"t","key":" secret "}""")]
    public void Deserialize_LeavesPasswordsTokensCertificatesAndClientSecretsExactlyAsStored(AccountType type, string json)
    {
        var credentials = DeploymentAccountCredentialsConverter.Deserialize(type, json);

        DeploymentAccountCredentialsConverter.Serialize(credentials).ShouldBe(DeploymentAccountCredentialsConverter.Serialize(JsonSerializer.Deserialize(json, credentials.GetType(), new JsonSerializerOptions { PropertyNameCaseInsensitive = true })));
    }

    [Fact]
    public void Merge_AnEditThatSetsAKeyWithWhitespace_StoresItTrimmed()
    {
        var stored = DeploymentAccountCredentialsConverter.Serialize(new AwsCredentials { AccessKey = "AKIAOLD", SecretKey = "old" });

        var merged = (AwsCredentials)DeploymentAccountCredentialsMerger.Merge(AccountType.AmazonWebServicesAccount, stored, AccountType.AmazonWebServicesAccount, Json("""{"accessKey":"AKIANEW\r\n","secretKey":" new-secret\t"}"""), null);

        (merged.AccessKey, merged.SecretKey).ShouldBe(("AKIANEW", "new-secret"));
    }

    // An edit form sends a secret it does not have as blank; whitespace only is blank too, so the stored secret stays.
    [Fact]
    public void Merge_AWhitespaceOnlySecret_KeepsTheStoredSecret()
    {
        var stored = DeploymentAccountCredentialsConverter.Serialize(new AwsCredentials { AccessKey = "AKIAOLD", SecretKey = "stored" });

        var merged = (AwsCredentials)DeploymentAccountCredentialsMerger.Merge(AccountType.AmazonWebServicesAccount, stored, AccountType.AmazonWebServicesAccount, Json("""{"secretKey":" \n"}"""), null);

        merged.SecretKey.ShouldBe("stored");
    }

    [Fact]
    public void Merge_APasswordWithSpaces_IsKeptExactly()
    {
        var stored = DeploymentAccountCredentialsConverter.Serialize(new UsernamePasswordCredentials { Username = "admin", Password = "old" });

        var merged = (UsernamePasswordCredentials)DeploymentAccountCredentialsMerger.Merge(AccountType.UsernamePassword, stored, AccountType.UsernamePassword, Json("""{"password":" spaced pass "}"""), null);

        merged.Password.ShouldBe(" spaced pass ");
    }

    [Fact]
    public void Merge_AnEditThatDoesNotTouchAStoredKeyWithWhitespace_StoresItTrimmed()
    {
        var merged = (AwsCredentials)DeploymentAccountCredentialsMerger.Merge(AccountType.AmazonWebServicesAccount, """{"accessKey":" AKIAOLD\n","secretKey":"secret\n"}""", AccountType.AmazonWebServicesAccount, Json("{}"), null);

        DeploymentAccountCredentialsConverter.Serialize(merged).ShouldBe("""{"accessKey":"AKIAOLD","secretKey":"secret"}""");
    }

    [Theory]
    [InlineData("""{"accessKey":" AKIA","secretKey":"s"}""", new[] { "AccessKey" })]
    [InlineData("""{"AccessKey":"AKIA","SecretKey":"s\n"}""", new[] { "SecretKey" })]
    [InlineData("""{"accessKey":"AKIA\u00A0","secretKey":"\ts"}""", new[] { "AccessKey", "SecretKey" })]
    [InlineData("""{"accessKey":"AKIA","secretKey":"s"}""", new string[0])]
    [InlineData("""{"accessKey":null}""", new string[0])]
    public void FieldsWithSurroundingWhitespace_NamesTheTrimmedFieldsSentWithIt(string json, string[] expected)
    {
        CredentialFieldTrimming.FieldsWithSurroundingWhitespace(typeof(AwsCredentials), Json(json)).ShouldBe(expected);
    }

    // === Test connection says it ignored the whitespace, so the account can be saved without it ===

    private readonly Mock<IDeploymentAccountDataProvider> _accounts = new();

    private sealed class SeeingTester : IAccountCredentialTester
    {
        public AwsCredentials Seen { get; private set; }

        public bool CanTest(AccountType accountType) => accountType == AccountType.AmazonWebServicesAccount;

        public Task<ConnectionTestResult> TestAsync(object credentials, CancellationToken ct)
        {
            Seen = (AwsCredentials)credentials;

            return Task.FromResult(new ConnectionTestResult { Successful = true, Cause = "AWS accepted the credentials as arn:aws:iam::1:user/ci." });
        }
    }

    private AccountConnectionTester Sut(IAccountCredentialTester tester) => new(new[] { tester }, _accounts.Object, new Mock<IResourceUsageFinder>().Object, new Mock<ITargetConnectionTester>().Object, new AccountConnectionTestSetting { TimeoutSeconds = 5 });

    private const string WhitespaceNote = " had leading or trailing whitespace (a space, tab, line break or non-breaking space), which is never part of such a value, so Squid ignored it. Save the account to store the value without it.";

    [Fact]
    public async Task TestDraft_KeysWithWhitespace_AreTestedTrimmed_AndTheResultSaysSo()
    {
        var tester = new SeeingTester();

        var result = await Sut(tester).TestDraftAsync(new TestDeploymentAccountCommand { SpaceId = 1, AccountType = AccountType.AmazonWebServicesAccount, Credentials = Json("""{"accessKey":"AKIAQWERTY ","secretKey":"\u00A0secret-value\n"}""") }, CancellationToken.None);

        (tester.Seen.AccessKey, tester.Seen.SecretKey).ShouldBe(("AKIAQWERTY", "secret-value"));
        result.Successful.ShouldBeTrue();
        result.Cause.ShouldBe("AWS accepted the credentials as arn:aws:iam::1:user/ci. Note: AccessKey, SecretKey" + WhitespaceNote);
        result.Cause.ShouldNotContain("secret-value");
    }

    [Fact]
    public async Task TestDraft_CleanKeys_ResultUnchanged()
    {
        var result = await Sut(new SeeingTester()).TestDraftAsync(new TestDeploymentAccountCommand { SpaceId = 1, AccountType = AccountType.AmazonWebServicesAccount, Credentials = Json("""{"accessKey":"AKIAQWERTY","secretKey":"secret"}""") }, CancellationToken.None);

        result.Cause.ShouldBe("AWS accepted the credentials as arn:aws:iam::1:user/ci.");
    }

    [Fact]
    public async Task TestSaved_AnAccountStoredWithWhitespace_IsTestedTrimmed_AndTheResultSaysSo()
    {
        var tester = new SeeingTester();
        _accounts.Setup(a => a.GetAccountByIdAsync(7, It.IsAny<CancellationToken>())).ReturnsAsync(new DeploymentAccount { Id = 7, SpaceId = 1, AccountType = AccountType.AmazonWebServicesAccount, Credentials = """{"accessKey":"AKIAQWERTY","secretKey":"secret-value\r\n"}""" });

        var result = await Sut(tester).TestSavedAsync(new TestSavedDeploymentAccountCommand { SpaceId = 1, AccountId = 7 }, CancellationToken.None);

        tester.Seen.SecretKey.ShouldBe("secret-value");
        result.Cause.ShouldBe("AWS accepted the credentials as arn:aws:iam::1:user/ci. Note: SecretKey" + WhitespaceNote);
    }
}
