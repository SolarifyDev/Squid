namespace Squid.CloudAuth.Aws;

/// <summary>An AWS access key that signs requests; <see cref="SessionToken"/> is set for temporary (STS) credentials.</summary>
public sealed record AwsSigningCredentials(string AccessKeyId, string SecretAccessKey, string SessionToken = null)
{
    public bool HasSessionToken => !string.IsNullOrEmpty(SessionToken);
}
