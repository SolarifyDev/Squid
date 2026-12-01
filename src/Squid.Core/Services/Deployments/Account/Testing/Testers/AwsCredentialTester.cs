using Squid.CloudAuth.Aws;
using Squid.Core.Services.Http;
using Squid.Message.Enums;
using Squid.Message.Models.Connectivity;
using Squid.Message.Models.Deployments.Account;

namespace Squid.Core.Services.Deployments.Account.Testing.Testers;

/// <summary>
/// Proves AWS credentials with STS, the service every AWS identity can call: an access key asks GetCallerIdentity, a role
/// account assumes its role with its key, an OIDC account assumes its role with its web identity token. Each answer names
/// the identity (an ARN). Uses the global endpoint, so keys of the China and GovCloud partitions are not covered. A refused
/// key gets the verdict the kubectl-context scripts print (<see cref="AwsKeyVerdicts"/>).
/// </summary>
public class AwsCredentialTester(ISquidHttpClientFactory httpClientFactory, TimeProvider clock = null) : IAccountCredentialTester
{
    public const string Endpoint = AwsStsClient.GlobalEndpoint;
    public const string SigningRegion = "us-east-1";
    public const string Who = "this account";
    private const string SessionName = "squid-connection-test";

    public bool CanTest(AccountType accountType) => accountType is AccountType.AmazonWebServicesAccount or AccountType.AmazonWebServicesRoleAccount or AccountType.AmazonWebServicesOidcAccount;

    public async Task<ConnectionTestResult> TestAsync(object credentials, CancellationToken ct)
    {
        if (credentials is not (AwsCredentials or AwsRoleCredentials or AwsOidcCredentials))
            return CredentialTestResults.Failed("The account has no AWS credentials to test.");

        var key = AccessKeyOf(credentials);

        if (key != null && AwsKeyVerdicts.IsTemporaryKeyWithoutSessionToken(key))
            return CredentialTestResults.Failed(Sentence(AwsKeyVerdicts.TemporaryKeyWithoutSessionToken(Who, key.AccessKeyId)));

        using var client = httpClientFactory.CreateClient();
        var sts = new AwsStsClient(client, new Uri(Endpoint), SigningRegion, clock);

        try
        {
            var result = await CallAsync(sts, credentials, key, ct).ConfigureAwait(false);

            return CredentialTestResults.Passed($"AWS accepted the credentials as {result.Arn}.", result.Arn);
        }
        catch (AwsServiceException refused)
        {
            return CredentialTestResults.Failed(Explain(refused, key), $"{refused.Code}: {refused.ServiceMessage}");
        }
    }

    private static Task<AwsStsResult> CallAsync(AwsStsClient sts, object credentials, AwsSigningCredentials key, CancellationToken ct) => credentials switch
    {
        AwsCredentials => sts.GetCallerIdentityAsync(key, ct),
        AwsRoleCredentials role => sts.AssumeRoleAsync(key, new AwsAssumeRoleRequest(role.RoleArn, SessionName, role.ExternalId, 900), ct),
        AwsOidcCredentials oidc => sts.AssumeRoleWithWebIdentityAsync(new AwsWebIdentityRequest(oidc.RoleArn, SessionName, oidc.WebIdentityToken), ct),
        _ => throw new ArgumentOutOfRangeException(nameof(credentials))
    };

    // A verdict about the key when the refusal is about the key (wrong secret, unknown key ID), else AWS's own explanation.
    private static string Explain(AwsServiceException refused, AwsSigningCredentials key) => (key == null ? null : AwsKeyVerdicts.ForRefusal(refused.Code, new AwsKeyCheck(Who, key.AccessKeyId, SigningRegion, new Uri(Endpoint)))) ?? refused.Explanation;

    private static AwsSigningCredentials AccessKeyOf(object credentials) => credentials switch
    {
        AwsCredentials key => Key(key.AccessKey, key.SecretKey),
        AwsRoleCredentials role => Key(role.AccessKey, role.SecretKey),
        _ => null
    };

    private static AwsSigningCredentials Key(string accessKey, string secretKey) => new(accessKey ?? string.Empty, secretKey ?? string.Empty);

    private static string Sentence(string text) => char.ToUpperInvariant(text[0]) + text[1..];
}
