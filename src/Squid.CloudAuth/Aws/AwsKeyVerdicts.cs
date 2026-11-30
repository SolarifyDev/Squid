namespace Squid.CloudAuth.Aws;

/// <summary>
/// The key an AWS verdict is about and where it was checked: who owns it (e.g. <c>account 'ops' (id 5, ...)</c>), its
/// access key ID, the signing region and the STS endpoint asked.
/// </summary>
public sealed record AwsKeyCheck(string Who, string AccessKeyId, string Region, Uri Sts);

/// <summary>
/// Plain-language verdicts for an access key AWS refused, each ending in facts that reveal no secret: the key type, the
/// last four characters of the key ID, the region and the STS endpoint. Never the secret key, a session token or the
/// whole key ID. The kubectl-context scripts print the same texts, and their tests compare against these methods.
/// </summary>
public static class AwsKeyVerdicts
{
    public const string LongTermPrefix = "AKIA";
    public const string TemporaryPrefix = "ASIA";

    /// <summary>The verdict for a refusal of a request signed with the key, or null when the code is not about the key.</summary>
    public static string ForRefusal(string code, AwsKeyCheck check) => code switch
    {
        "SignatureDoesNotMatch" => SecretDoesNotMatch(check),
        "InvalidClientTokenId" => UnknownAccessKey(check),
        _ => null
    };

    public static string SecretDoesNotMatch(AwsKeyCheck check) => $"AWS rejected the secret key of {check.Who}: SignatureDoesNotMatch, so the Secret Access Key does not belong to its access key ID. Enter the secret key issued with that access key, or create a new key pair ({Facts(check)}).";

    /// <param name="partition">The partition whose default STS was asked as well (e.g. <c>aws</c>); null when the STS that refused is that one.</param>
    public static string UnknownAccessKey(AwsKeyCheck check, string partition = null, Uri partitionSts = null)
    {
        var alsoChecked = partition == null ? string.Empty : $", and the {partition} partition's STS {partitionSts} does not know it either";

        return $"AWS does not recognize the access key ID of {check.Who}: InvalidClientTokenId{alsoChecked}. The key was deleted, deactivated or mistyped, or belongs to another AWS partition (aws, aws-cn, aws-us-gov). Enter an active access key of the {partition ?? AwsEndpoints.Partition(check.Region)} partition ({Facts(check)}).";
    }

    /// <summary>A temporary (ASIA) key is valid only with its session token, which Squid's AWS accounts do not store.</summary>
    public static string TemporaryKeyWithoutSessionToken(string who, string accessKeyId) => $"the Access Key ID of {who} is a temporary key ({TemporaryPrefix}, ****{LastFour(accessKeyId)}), which AWS accepts only with the session token issued with it, and Squid stores no session token. Use a long-term access key ({LongTermPrefix}) of an IAM user, or an AWS role or OIDC account for temporary credentials.";

    public static bool IsTemporaryKeyWithoutSessionToken(AwsSigningCredentials credentials) => credentials.AccessKeyId?.StartsWith(TemporaryPrefix, StringComparison.Ordinal) == true && !credentials.HasSessionToken;

    public static string Facts(AwsKeyCheck check)
    {
        var where = $"region {check.Region}; STS {check.Sts}";

        return string.IsNullOrEmpty(check.AccessKeyId) ? where : $"access key ****{LastFour(check.AccessKeyId)}, {KeyKind(check.AccessKeyId)}; {where}";
    }

    public static string KeyKind(string accessKeyId)
    {
        if (accessKeyId.StartsWith(LongTermPrefix, StringComparison.Ordinal)) return $"a long-term key ({LongTermPrefix})";

        return accessKeyId.StartsWith(TemporaryPrefix, StringComparison.Ordinal) ? $"a temporary key ({TemporaryPrefix})" : $"not an AWS access key ID (those start with {LongTermPrefix} or {TemporaryPrefix})";
    }

    // Like bash's ${key: -4}: nothing for a value shorter than four characters.
    public static string LastFour(string accessKeyId) => accessKeyId is { Length: >= 4 } ? accessKeyId[^4..] : string.Empty;
}
