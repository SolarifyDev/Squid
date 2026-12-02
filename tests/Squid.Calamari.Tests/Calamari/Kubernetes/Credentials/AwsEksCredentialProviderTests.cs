using System.Net;
using System.Web;
using Squid.Calamari.Kubernetes.Credentials;
using Squid.Calamari.Kubernetes.Credentials.Providers.AwsEks;

namespace Squid.Calamari.Tests.Calamari.Kubernetes.Credentials;

/// <summary>
/// Which AWS identity the EKS token is signed with, for every account mode the kubectl-context script hands the plugin:
/// static key, static key + session token, role chain (account role, endpoint role) and web identity. AWS is a
/// <see cref="FakeAws"/>, so each test proves the exact STS calls, their order and the key that signed each.
/// </summary>
public class AwsEksCredentialProviderTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 29, 10, 0, 0, TimeSpan.Zero);

    private static readonly Dictionary<string, string> StaticKey = new() { ["AWS_ACCESS_KEY_ID"] = "AKIASTATIC", ["AWS_SECRET_ACCESS_KEY"] = "static-secret", ["AWS_SESSION_TOKEN"] = "" };

    private static async Task<(KubeCredential Credential, FakeAws Aws)> GetAsync(FakeAws aws, Dictionary<string, string> env, params string[] args)
    {
        var provider = new AwsEksCredentialProvider(aws.Client(), new FixedClock(Now));
        var request = KubeCredentialRequest.Parse(new[] { "--provider=aws-eks", "--cluster-name=prod", "--region=us-east-1" }.Concat(args), env);

        return (await provider.GetAsync(request, CancellationToken.None), aws);
    }

    private static System.Collections.Specialized.NameValueCollection TokenQuery(KubeCredential credential) => HttpUtility.ParseQueryString(AwsEksTokenTests.Decode(credential.Token).Query);

    [Fact]
    public async Task StaticKey_SignsOffline_WithoutCallingAws_AndEmptySessionTokenIsIgnored()
    {
        var (credential, aws) = await GetAsync(new FakeAws(), StaticKey);

        aws.Requests.ShouldBeEmpty();
        TokenQuery(credential)["X-Amz-Credential"].ShouldStartWith("AKIASTATIC/");
        TokenQuery(credential)["X-Amz-Security-Token"].ShouldBeNull();
        credential.ExpiresAt.ShouldBe(Now.AddMinutes(14));
    }

    [Fact]
    public async Task StaticKeyWithSessionToken_CarriesTheTokenInTheSignedUrl()
    {
        var (credential, _) = await GetAsync(new FakeAws(), new Dictionary<string, string>(StaticKey) { ["AWS_SESSION_TOKEN"] = "temporary-session" });

        TokenQuery(credential)["X-Amz-Security-Token"].ShouldBe("temporary-session");
    }

    [Fact]
    public async Task RoleChain_AssumesEachRoleInOrder_WithTheCredentialsBeforeIt_AndSignsWithTheLast()
    {
        var aws = new FakeAws()
            .Respond(HttpStatusCode.OK, FakeAws.AssumedRole("AssumeRole", "ASIAACCOUNTROLE", "account-role-secret", "account-role-session", "arn:aws:sts::1:assumed-role/deployer/squid-deploy"))
            .Respond(HttpStatusCode.OK, FakeAws.AssumedRole("AssumeRole", "ASIAENDPOINTROLE", "endpoint-role-secret", "endpoint-role-session", "arn:aws:sts::2:assumed-role/eks/squid-deploy"));

        var (credential, _) = await GetAsync(aws, new Dictionary<string, string>(StaticKey) { ["SQUID_AWS_EXTERNAL_ID_1"] = "ext-1" }, "--assume-role-arn=arn:aws:iam::1:role/deployer", "--assume-role-external-id-env=SQUID_AWS_EXTERNAL_ID_1", "--assume-role-duration-seconds=1800", "--assume-role-arn=arn:aws:iam::2:role/eks");

        aws.Requests.Count.ShouldBe(2);
        aws.Requests[0].Request.RequestUri.ToString().ShouldBe("https://sts.us-east-1.amazonaws.com/");
        aws.Requests[0].Body.ShouldBe("Action=AssumeRole&RoleArn=arn%3Aaws%3Aiam%3A%3A1%3Arole%2Fdeployer&RoleSessionName=squid-deploy&DurationSeconds=1800&ExternalId=ext-1&Version=2011-06-15");
        FakeAws.Authorization(aws.Requests[0].Request).ShouldStartWith("AWS4-HMAC-SHA256 Credential=AKIASTATIC/20261129/us-east-1/sts/aws4_request");
        aws.Requests[1].Body.ShouldBe("Action=AssumeRole&RoleArn=arn%3Aaws%3Aiam%3A%3A2%3Arole%2Feks&RoleSessionName=squid-deploy&Version=2011-06-15");
        FakeAws.Authorization(aws.Requests[1].Request).ShouldStartWith("AWS4-HMAC-SHA256 Credential=ASIAACCOUNTROLE/");
        aws.Requests[1].Request.Headers.GetValues("X-Amz-Security-Token").Single().ShouldBe("account-role-session");
        TokenQuery(credential)["X-Amz-Credential"].ShouldStartWith("ASIAENDPOINTROLE/");
        TokenQuery(credential)["X-Amz-Security-Token"].ShouldBe("endpoint-role-session");
    }

    [Fact]
    public async Task WebIdentity_ExchangesTheTokenFileUnsigned_ThenAssumesTheEndpointRole()
    {
        var tokenFile = Path.GetTempFileName();
        await File.WriteAllTextAsync(tokenFile, "eyJ.web.identity\n");

        try
        {
            var aws = new FakeAws()
                .Respond(HttpStatusCode.OK, FakeAws.AssumedRole("AssumeRoleWithWebIdentity", "ASIAWEB", "web-secret", "web-session", "arn:aws:sts::1:assumed-role/oidc/squid-deploy"))
                .Respond(HttpStatusCode.OK, FakeAws.AssumedRole("AssumeRole", "ASIAEP", "ep-secret", "ep-session", "arn:aws:sts::2:assumed-role/eks/squid-deploy"));

            var (credential, _) = await GetAsync(aws, new Dictionary<string, string> { ["AWS_WEB_IDENTITY_TOKEN_FILE"] = tokenFile, ["AWS_ROLE_ARN"] = "arn:aws:iam::1:role/oidc" }, "--assume-role-arn=arn:aws:iam::2:role/eks");

            FakeAws.Authorization(aws.Requests[0].Request).ShouldBeNull();
            aws.Requests[0].Body.ShouldBe("Action=AssumeRoleWithWebIdentity&RoleArn=arn%3Aaws%3Aiam%3A%3A1%3Arole%2Foidc&RoleSessionName=squid-deploy&WebIdentityToken=eyJ.web.identity&Version=2011-06-15");
            FakeAws.Authorization(aws.Requests[1].Request).ShouldStartWith("AWS4-HMAC-SHA256 Credential=ASIAWEB/");
            TokenQuery(credential)["X-Amz-Credential"].ShouldStartWith("ASIAEP/");
        }
        finally
        {
            File.Delete(tokenFile);
        }
    }

    [Fact]
    public async Task AccessKeyWinsOverAmbientWebIdentity_LikeTheAwsCliChain()
    {
        var (credential, aws) = await GetAsync(new FakeAws(), new Dictionary<string, string>(StaticKey) { ["AWS_WEB_IDENTITY_TOKEN_FILE"] = "/nonexistent", ["AWS_ROLE_ARN"] = "arn:aws:iam::9:role/ambient" });

        aws.Requests.ShouldBeEmpty();
        TokenQuery(credential)["X-Amz-Credential"].ShouldStartWith("AKIASTATIC/");
    }

    [Theory]
    [InlineData("AccessDenied", "AWS refused to let these credentials assume the role: AccessDenied — check the role ARN, its trust policy and the external id. (while assuming role arn:aws:iam::1:role/deployer; An error occurred (AccessDenied) when calling the AssumeRole operation: not authorized)")]
    [InlineData("InvalidClientTokenId", "AWS rejected the access key: InvalidClientTokenId — the key is wrong or deactivated. (while assuming role arn:aws:iam::1:role/deployer; An error occurred (InvalidClientTokenId) when calling the AssumeRole operation: not authorized)")]
    [InlineData("SignatureDoesNotMatch", "AWS rejected the secret key: SignatureDoesNotMatch — the secret key does not belong to this access key. (while assuming role arn:aws:iam::1:role/deployer; An error occurred (SignatureDoesNotMatch) when calling the AssumeRole operation: not authorized)")]
    [InlineData("RegionDisabledException", "AWS refused the credentials: RegionDisabledException — not authorized (while assuming role arn:aws:iam::1:role/deployer; An error occurred (RegionDisabledException) when calling the AssumeRole operation: not authorized)")]
    public async Task AssumeRoleRefused_SaysWhichStepFailedAndWhy(string code, string expected)
    {
        var aws = new FakeAws().Respond(HttpStatusCode.Forbidden, FakeAws.StsError(code, "not authorized"));

        var failure = await Should.ThrowAsync<KubeCredentialException>(() => GetAsync(aws, StaticKey, "--assume-role-arn=arn:aws:iam::1:role/deployer"));

        failure.Message.ShouldBe(expected);
        failure.Message.ShouldNotContain("static-secret");
    }

    [Theory]
    [InlineData("InvalidIdentityToken")]
    [InlineData("ExpiredTokenException")]
    public async Task WebIdentityRefused_SaysTheTokenWasRejected(string code)
    {
        var tokenFile = Path.GetTempFileName();
        await File.WriteAllTextAsync(tokenFile, "eyJ.expired");

        try
        {
            var aws = new FakeAws().Respond(HttpStatusCode.BadRequest, FakeAws.StsError(code, "Token expired"));

            var failure = await Should.ThrowAsync<KubeCredentialException>(() => GetAsync(aws, new Dictionary<string, string> { ["AWS_WEB_IDENTITY_TOKEN_FILE"] = tokenFile, ["AWS_ROLE_ARN"] = "arn:aws:iam::1:role/oidc" }));

            failure.Message.ShouldStartWith($"AWS rejected the web identity token: {code} — it has expired or the role does not trust its issuer. (while exchanging the web identity token for role arn:aws:iam::1:role/oidc;");
        }
        finally
        {
            File.Delete(tokenFile);
        }
    }

    [Fact]
    public async Task StsUnreachable_SaysCheckNetwork_NamingTheRegionalEndpoint()
    {
        var aws = new FakeAws().Unreachable("Name or service not known (sts.us-east-1.amazonaws.com:443)");

        var failure = await Should.ThrowAsync<KubeCredentialException>(() => GetAsync(aws, StaticKey, "--assume-role-arn=arn:aws:iam::1:role/deployer"));

        failure.Message.ShouldBe("Squid could not reach AWS at https://sts.us-east-1.amazonaws.com/ while assuming role arn:aws:iam::1:role/deployer: Name or service not known (sts.us-east-1.amazonaws.com:443). Check that the Squid server can reach AWS (proxy, firewall, DNS).");
    }

    [Theory]
    [InlineData("AWS_ACCESS_KEY_ID=AKIA", "AWS_ACCESS_KEY_ID is set but AWS_SECRET_ACCESS_KEY is empty.")]
    [InlineData("AWS_WEB_IDENTITY_TOKEN_FILE=/tmp/x", "AWS_WEB_IDENTITY_TOKEN_FILE is set but AWS_ROLE_ARN is empty.")]
    [InlineData("AWS_WEB_IDENTITY_TOKEN_FILE=/nonexistent/squid-token;AWS_ROLE_ARN=arn:aws:iam::1:role/r", "the web identity token file /nonexistent/squid-token does not exist.")]
    [InlineData("", "no AWS credentials were passed to the credential plugin: neither AWS_ACCESS_KEY_ID nor AWS_WEB_IDENTITY_TOKEN_FILE is set.")]
    public async Task MissingCredentials_NameTheMissingInput(string env, string expected)
    {
        var variables = env.Split(';', StringSplitOptions.RemoveEmptyEntries).Select(v => v.Split('=', 2)).ToDictionary(v => v[0], v => v[1]);

        var failure = await Should.ThrowAsync<KubeCredentialException>(() => GetAsync(new FakeAws(), variables));

        failure.Message.ShouldBe(expected);
    }

    [Theory]
    [InlineData(new[] { "--provider=aws-eks", "--region=us-east-1" }, "--cluster-name is required.")]
    [InlineData(new[] { "--provider=aws-eks", "--cluster-name=prod" }, "--region is required.")]
    [InlineData(new[] { "--provider=aws-eks", "--cluster-name=prod", "--region=us-iso-east-1" }, "AWS region 'us-iso-east-1' is not in a partition squid-calamari signs for (aws, aws-cn, aws-us-gov); use the AWS CLI (aws eks get-token) for it.")]
    [InlineData(new[] { "--provider=aws-eks", "--cluster-name=prod", "--region=us-east-1", "--assume-role-external-id-env=X" }, "--assume-role-external-id-env must follow the --assume-role-arn it applies to.")]
    [InlineData(new[] { "--provider=aws-eks", "--cluster-name=prod", "--region=us-east-1", "--assume-role-arn=a", "--assume-role-duration-seconds=1h" }, "--assume-role-duration-seconds must be a whole number of seconds, not '1h'.")]
    [InlineData(new[] { "--provider=aws-eks", "--cluster-name=prod", "--region=us-east-1", "--assume-role-arn=a", "--assume-role-external-id-env=SQUID_AWS_EXTERNAL_ID_1" }, "--assume-role-external-id-env names SQUID_AWS_EXTERNAL_ID_1, but that environment variable is empty.")]
    public void Options_Invalid_SayWhatIsWrong(string[] args, string expected)
    {
        Should.Throw<KubeCredentialException>(() => AwsEksOptions.Parse(KubeCredentialRequest.Parse(args, StaticKey))).Message.ShouldBe(expected);
    }

    [Fact]
    public void Options_RoleChain_KeepsEachRolesOwnExternalIdAndDuration()
    {
        var options = AwsEksOptions.Parse(KubeCredentialRequest.Parse(new[] { "--cluster-name=prod", "--region=cn-north-1", "--assume-role-arn=a", "--assume-role-duration-seconds=900", "--assume-role-arn=b", "--assume-role-external-id-env=EXT_B" }, new Dictionary<string, string>(StaticKey) { ["EXT_B"] = "eb" }));

        options.RoleChain.Select(r => (r.RoleArn, r.ExternalId, r.DurationSeconds, r.SessionName)).ShouldBe(new[] { ("a", (string)null, (int?)900, "squid-deploy"), ("b", "eb", (int?)null, "squid-deploy") });
    }
}
