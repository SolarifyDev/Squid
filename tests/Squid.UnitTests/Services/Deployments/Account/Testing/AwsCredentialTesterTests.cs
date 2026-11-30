using System.Linq;
using System.Net;
using System.Net.Http;
using Squid.Core.Services.Deployments.Account.Testing.Testers;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Account;

namespace Squid.UnitTests.Services.Deployments.Account.Testing;

public class AwsCredentialTesterTests
{
    private const string CallerIdentity = """
        <GetCallerIdentityResponse xmlns="https://sts.amazonaws.com/doc/2011-06-15/">
          <GetCallerIdentityResult><Arn>arn:aws:iam::123456789012:user/deployer</Arn><UserId>AIDA</UserId><Account>123456789012</Account></GetCallerIdentityResult>
        </GetCallerIdentityResponse>
        """;

    private const string AssumedRole = """
        <AssumeRoleResponse xmlns="https://sts.amazonaws.com/doc/2011-06-15/">
          <AssumeRoleResult><AssumedRoleUser><Arn>arn:aws:sts::123456789012:assumed-role/deploy/squid-connection-test</Arn><AssumedRoleId>AROA:x</AssumedRoleId></AssumedRoleUser><Credentials><SessionToken>never-returned</SessionToken></Credentials></AssumeRoleResult>
        </AssumeRoleResponse>
        """;

    private static string Error(string code, string message) => $"""<ErrorResponse xmlns="https://sts.amazonaws.com/doc/2011-06-15/"><Error><Type>Sender</Type><Code>{code}</Code><Message>{message}</Message></Error><RequestId>r</RequestId></ErrorResponse>""";

    private static readonly TimeProvider Clock = new FixedClock(new DateTimeOffset(2026, 11, 29, 10, 0, 0, TimeSpan.Zero));

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    [Fact]
    public async Task AccessKey_Accepted_ReturnsTheCallerArn_FromASignedGetCallerIdentity()
    {
        var http = new FakeHttp(HttpStatusCode.OK, CallerIdentity);

        var result = await new AwsCredentialTester(http.Factory(), Clock).TestAsync(new AwsCredentials { AccessKey = "AKIAEXAMPLE", SecretKey = "secret-key-value" }, CancellationToken.None);

        result.Successful.ShouldBeTrue();
        result.Identity.ShouldBe("arn:aws:iam::123456789012:user/deployer");
        http.Request.RequestUri.ToString().ShouldBe(AwsCredentialTester.Endpoint);
        http.RequestBody.ShouldBe("Action=GetCallerIdentity&Version=2011-06-15");
        http.Request.Headers.GetValues("Authorization").Single().ShouldStartWith("AWS4-HMAC-SHA256 Credential=AKIAEXAMPLE/20261129/us-east-1/sts/aws4_request");
        http.RequestBody.ShouldNotContain("secret-key-value");
    }

    [Theory]
    [InlineData("InvalidClientTokenId", "AWS does not recognize the access key ID of this account: InvalidClientTokenId. The key was deleted, deactivated or mistyped, or belongs to another AWS partition (aws, aws-cn, aws-us-gov). Enter an active access key of the aws partition (access key ****WXYZ, a long-term key (AKIA); region us-east-1; STS https://sts.amazonaws.com/).")]
    [InlineData("SignatureDoesNotMatch", "AWS rejected the secret key of this account: SignatureDoesNotMatch, so the Secret Access Key does not belong to its access key ID. Enter the secret key issued with that access key, or create a new key pair (access key ****WXYZ, a long-term key (AKIA); region us-east-1; STS https://sts.amazonaws.com/).")]
    public async Task AccessKey_Rejected_ExplainsWhy_WithTheFacts_NeverTheSecretOrWholeKeyId(string code, string cause)
    {
        var http = new FakeHttp(HttpStatusCode.Forbidden, Error(code, "The security token included in the request is invalid."));

        var result = await new AwsCredentialTester(http.Factory(), Clock).TestAsync(new AwsCredentials { AccessKey = "AKIAQWERTYUIOP12WXYZ", SecretKey = "the-secret-value" }, CancellationToken.None);

        result.Successful.ShouldBeFalse();
        result.Cause.ShouldBe(cause);
        result.Output.ShouldContain(code);
        (result.Cause + result.Output).ShouldNotContain("the-secret-value");
        (result.Cause + result.Output).ShouldNotContain("AKIAQWERTYUIOP12WXYZ");
    }

    [Theory]
    [InlineData("InvalidClientTokenId", "AWS does not recognize the access key ID of this account")]
    [InlineData("SignatureDoesNotMatch", "AWS rejected the secret key of this account")]
    [InlineData("AccessDenied", "AWS refused to let these credentials assume the role: AccessDenied")]
    public async Task RoleAccount_KeyRefused_GetsTheKeyVerdict_OtherRefusalsKeepTheirs(string code, string cause)
    {
        var http = new FakeHttp(HttpStatusCode.Forbidden, Error(code, "refused"));

        var result = await new AwsCredentialTester(http.Factory(), Clock).TestAsync(new AwsRoleCredentials { AccessKey = "AKIAQWERTYUIOP12WXYZ", SecretKey = "s", RoleArn = "arn:aws:iam::1:role/x" }, CancellationToken.None);

        result.Cause.ShouldStartWith(cause);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TemporaryKey_IsRefusedBeforeCallingAws_SayingItNeedsASessionToken(bool roleAccount)
    {
        var http = new FakeHttp(HttpStatusCode.OK, CallerIdentity);
        object credentials = roleAccount ? new AwsRoleCredentials { AccessKey = "ASIAQWERTYUIOP12WXYZ", SecretKey = "s", RoleArn = "arn:aws:iam::1:role/x" } : new AwsCredentials { AccessKey = "ASIAQWERTYUIOP12WXYZ", SecretKey = "s" };

        var result = await new AwsCredentialTester(http.Factory(), Clock).TestAsync(credentials, CancellationToken.None);

        result.Successful.ShouldBeFalse();
        result.Cause.ShouldBe("The Access Key ID of this account is a temporary key (ASIA, ****WXYZ), which AWS accepts only with the session token issued with it, and Squid stores no session token. Use a long-term access key (AKIA) of an IAM user, or an AWS role or OIDC account for temporary credentials.");
        http.Request.ShouldBeNull("nothing is sent to AWS");
    }

    [Fact]
    public async Task RoleAccount_AssumesTheRole_WithItsExternalId_AndReturnsTheAssumedRoleArn_NotTheSessionCredentials()
    {
        var http = new FakeHttp(HttpStatusCode.OK, AssumedRole);

        var result = await new AwsCredentialTester(http.Factory(), Clock).TestAsync(new AwsRoleCredentials { AccessKey = "AKIA", SecretKey = "s", RoleArn = "arn:aws:iam::123456789012:role/deploy", ExternalId = "ext-1" }, CancellationToken.None);

        result.Successful.ShouldBeTrue();
        result.Identity.ShouldBe("arn:aws:sts::123456789012:assumed-role/deploy/squid-connection-test");
        http.RequestBody.ShouldContain("Action=AssumeRole&RoleArn=arn%3Aaws%3Aiam%3A%3A123456789012%3Arole%2Fdeploy");
        http.RequestBody.ShouldContain("ExternalId=ext-1");
        http.Request.Headers.Contains("Authorization").ShouldBeTrue();
        (result.Output + result.Cause).ShouldNotContain("never-returned");
    }

    [Fact]
    public async Task RoleAccount_NotAllowedToAssume_SaysToCheckTheTrustPolicy()
    {
        var http = new FakeHttp(HttpStatusCode.Forbidden, Error("AccessDenied", "User is not authorized to perform: sts:AssumeRole"));

        var result = await new AwsCredentialTester(http.Factory(), Clock).TestAsync(new AwsRoleCredentials { AccessKey = "AKIA", SecretKey = "s", RoleArn = "arn:aws:iam::1:role/x" }, CancellationToken.None);

        result.Cause.ShouldContain("trust policy");
    }

    [Fact]
    public async Task OidcAccount_SendsItsTokenUnsigned_AndExplainsAnExpiredToken()
    {
        var http = new FakeHttp(HttpStatusCode.BadRequest, Error("ExpiredTokenException", "Token expired"));

        var result = await new AwsCredentialTester(http.Factory(), Clock).TestAsync(new AwsOidcCredentials { RoleArn = "arn:aws:iam::1:role/oidc", WebIdentityToken = "eyJ.token" }, CancellationToken.None);

        http.Request.Headers.Contains("Authorization").ShouldBeFalse();
        http.RequestBody.ShouldContain("Action=AssumeRoleWithWebIdentity");
        http.RequestBody.ShouldContain("WebIdentityToken=eyJ.token");
        result.Cause.ShouldContain("web identity token");
    }

    [Theory]
    [InlineData(AccountType.AmazonWebServicesAccount, true)]
    [InlineData(AccountType.AmazonWebServicesRoleAccount, true)]
    [InlineData(AccountType.AmazonWebServicesOidcAccount, true)]
    [InlineData(AccountType.Token, false)]
    public void CanTest_TheThreeAwsAccountTypes(AccountType type, bool expected)
    {
        new AwsCredentialTester(new FakeHttp(HttpStatusCode.OK, "").Factory()).CanTest(type).ShouldBe(expected);
    }
}
