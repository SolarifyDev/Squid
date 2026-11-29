using Squid.CloudAuth.Aws;
using Squid.Core.Services.Http;
using Squid.Message.Enums;
using Squid.Message.Models.Connectivity;
using Squid.Message.Models.Deployments.Account;

namespace Squid.Core.Services.Deployments.Account.Testing.Testers;

/// <summary>
/// Proves AWS credentials with STS, the service every AWS identity can call: an access key asks GetCallerIdentity, a role
/// account assumes its role with its key, an OIDC account assumes its role with its web identity token. Each answer names
/// the identity (an ARN). Uses the global endpoint, so keys of the China and GovCloud partitions are not covered.
/// </summary>
public class AwsCredentialTester(ISquidHttpClientFactory httpClientFactory, TimeProvider clock = null) : IAccountCredentialTester
{
    public const string Endpoint = AwsStsClient.GlobalEndpoint;
    private const string SessionName = "squid-connection-test";

    public bool CanTest(AccountType accountType) => accountType is AccountType.AmazonWebServicesAccount or AccountType.AmazonWebServicesRoleAccount or AccountType.AmazonWebServicesOidcAccount;

    public async Task<ConnectionTestResult> TestAsync(object credentials, CancellationToken ct)
    {
        if (credentials is not (AwsCredentials or AwsRoleCredentials or AwsOidcCredentials))
            return CredentialTestResults.Failed("The account has no AWS credentials to test.");

        using var client = httpClientFactory.CreateClient();
        var sts = new AwsStsClient(client, new Uri(Endpoint), "us-east-1", clock);

        try
        {
            var result = await CallAsync(sts, credentials, ct).ConfigureAwait(false);

            return CredentialTestResults.Passed($"AWS accepted the credentials as {result.Arn}.", result.Arn);
        }
        catch (AwsServiceException refused)
        {
            return CredentialTestResults.Failed(refused.Explanation, $"{refused.Code}: {refused.ServiceMessage}");
        }
    }

    private static Task<AwsStsResult> CallAsync(AwsStsClient sts, object credentials, CancellationToken ct) => credentials switch
    {
        AwsCredentials key => sts.GetCallerIdentityAsync(Key(key.AccessKey, key.SecretKey), ct),
        AwsRoleCredentials role => sts.AssumeRoleAsync(Key(role.AccessKey, role.SecretKey), new AwsAssumeRoleRequest(role.RoleArn, SessionName, role.ExternalId, 900), ct),
        AwsOidcCredentials oidc => sts.AssumeRoleWithWebIdentityAsync(new AwsWebIdentityRequest(oidc.RoleArn, SessionName, oidc.WebIdentityToken), ct),
        _ => throw new ArgumentOutOfRangeException(nameof(credentials))
    };

    private static AwsSigningCredentials Key(string accessKey, string secretKey) => new(accessKey, secretKey ?? string.Empty);
}
