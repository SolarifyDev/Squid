using Squid.CloudAuth.Aws;

namespace Squid.Calamari.Kubernetes.Credentials.Providers.AwsEks;

/// <summary>
/// The AWS identity a token is signed with, in the order the kubectl-context script has always applied: the account's
/// credentials from the environment (an access key, with its session token when temporary, or a web identity token
/// exchanged for its role), then each role of the chain assumed with the credentials before it (the role account's role,
/// then the target's endpoint role).
/// </summary>
public static class AwsCredentialChain
{
    public const string AccessKeyIdVariable = "AWS_ACCESS_KEY_ID";
    public const string SecretAccessKeyVariable = "AWS_SECRET_ACCESS_KEY";
    public const string SessionTokenVariable = "AWS_SESSION_TOKEN";
    public const string WebIdentityTokenFileVariable = "AWS_WEB_IDENTITY_TOKEN_FILE";
    public const string RoleArnVariable = "AWS_ROLE_ARN";

    public static async Task<AwsSigningCredentials> ResolveAsync(KubeCredentialRequest request, AwsEksOptions options, AwsStsClient sts, CancellationToken ct)
    {
        var credentials = await AccountCredentialsAsync(request, sts, ct).ConfigureAwait(false);

        foreach (var role in options.RoleChain)
            credentials = await AssumeAsync(credentials, role, sts, ct).ConfigureAwait(false);

        return credentials;
    }

    private static Task<AwsSigningCredentials> AccountCredentialsAsync(KubeCredentialRequest request, AwsStsClient sts, CancellationToken ct)
    {
        if (request.Env(AccessKeyIdVariable) != null) return Task.FromResult(StaticKey(request));
        if (request.Env(WebIdentityTokenFileVariable) != null) return WebIdentityAsync(request, sts, ct);

        throw new KubeCredentialException($"no AWS credentials were passed to the credential plugin: neither {AccessKeyIdVariable} nor {WebIdentityTokenFileVariable} is set.");
    }

    private static AwsSigningCredentials StaticKey(KubeCredentialRequest request)
    {
        var secret = request.Env(SecretAccessKeyVariable) ?? throw new KubeCredentialException($"{AccessKeyIdVariable} is set but {SecretAccessKeyVariable} is empty.");
        var key = new AwsSigningCredentials(request.Env(AccessKeyIdVariable), secret, request.Env(SessionTokenVariable));

        // AWS would refuse it as an unknown key (InvalidClientTokenId); say why before asking.
        if (AwsKeyVerdicts.IsTemporaryKeyWithoutSessionToken(key))
            throw new KubeCredentialException(AwsKeyVerdicts.TemporaryKeyWithoutSessionToken("the account", key.AccessKeyId));

        return key;
    }

    private static async Task<AwsSigningCredentials> WebIdentityAsync(KubeCredentialRequest request, AwsStsClient sts, CancellationToken ct)
    {
        var roleArn = request.Env(RoleArnVariable) ?? throw new KubeCredentialException($"{WebIdentityTokenFileVariable} is set but {RoleArnVariable} is empty.");
        var token = ReadWebIdentityToken(request.Env(WebIdentityTokenFileVariable));

        var result = await CallAsync(() => sts.AssumeRoleWithWebIdentityAsync(new AwsWebIdentityRequest(roleArn, AwsEksOptions.SessionName, token), ct), $"exchanging the web identity token for role {roleArn}", sts).ConfigureAwait(false);

        return result.Credentials;
    }

    private static async Task<AwsSigningCredentials> AssumeAsync(AwsSigningCredentials credentials, AwsAssumeRoleRequest role, AwsStsClient sts, CancellationToken ct)
    {
        var result = await CallAsync(() => sts.AssumeRoleAsync(credentials, role, ct), $"assuming role {role.RoleArn}", sts).ConfigureAwait(false);

        return result.Credentials;
    }

    private static string ReadWebIdentityToken(string path)
    {
        var token = File.Exists(path) ? File.ReadAllText(path).Trim() : throw new KubeCredentialException($"the web identity token file {path} does not exist.");

        return token.Length > 0 ? token : throw new KubeCredentialException($"the web identity token file {path} is empty.");
    }

    /// <summary>An AWS refusal or an unreachable STS becomes a message that says which step failed and why.</summary>
    internal static async Task<AwsStsResult> CallAsync(Func<Task<AwsStsResult>> call, string step, AwsStsClient sts)
    {
        try
        {
            return await call().ConfigureAwait(false);
        }
        catch (AwsServiceException refused)
        {
            throw new KubeCredentialException($"{refused.Explanation} (while {step}; {refused.Message})");
        }
        catch (HttpRequestException unreachable)
        {
            throw Unreachable(sts.Endpoint, step, unreachable.Message);
        }
        catch (TaskCanceledException timedOut)
        {
            throw Unreachable(sts.Endpoint, step, timedOut.Message);
        }
    }

    internal static KubeCredentialException Unreachable(Uri endpoint, string step, string reason) => new($"Squid could not reach AWS at {endpoint} while {step}: {reason}. Check that the Squid server can reach AWS (proxy, firewall, DNS).");
}
