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
    [InlineData("InvalidClientTokenId", "AWS rejected the access key: InvalidClientTokenId — the key is wrong or deactivated.")]
    [InlineData("SignatureDoesNotMatch", "AWS rejected the secret key: SignatureDoesNotMatch — the secret key does not belong to this access key.")]
    public async Task AccessKey_Rejected_ExplainsWhy(string code, string cause)
    {
        var http = new FakeHttp(HttpStatusCode.Forbidden, Error(code, "The security token included in the request is invalid."));

        var result = await new AwsCredentialTester(http.Factory(), Clock).TestAsync(new AwsCredentials { AccessKey = "AKIA", SecretKey = "s" }, CancellationToken.None);

        result.Successful.ShouldBeFalse();
        result.Cause.ShouldBe(cause);
        result.Output.ShouldContain(code);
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
