namespace Squid.CloudAuth.Aws;

/// <summary>Plain-language causes for the AWS error codes an STS credential exchange returns.</summary>
public static class AwsErrors
{
    public static string Explain(string code, string message) => code switch
    {
        "InvalidClientTokenId" => "AWS rejected the access key: InvalidClientTokenId — the key is wrong or deactivated.",
        "SignatureDoesNotMatch" => "AWS rejected the secret key: SignatureDoesNotMatch — the secret key does not belong to this access key.",
        "AccessDenied" => "AWS refused to let these credentials assume the role: AccessDenied — check the role ARN, its trust policy and the external id.",
        "InvalidIdentityToken" or "ExpiredTokenException" or "ExpiredToken" => $"AWS rejected the web identity token: {code} — it has expired or the role does not trust its issuer.",
        "ValidationError" => $"AWS rejected the request: {message}",
        _ => $"AWS refused the credentials: {code} — {message}"
    };
}
