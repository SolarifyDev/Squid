using Squid.CloudAuth.Aws;

namespace Squid.Calamari.Tests.CloudAuth.Aws;

/// <summary>
/// The verdicts the account's Test connection, squid-calamari and the kubectl-context scripts give for a refused AWS key,
/// and the partition each region's key is checked against. The texts are pinned literally here; the script tests compare
/// the scripts' output with these methods.
/// </summary>
public class AwsKeyVerdictsTests
{
    private static readonly AwsKeyCheck Check = new("account 'ops' (id 9, AmazonWebServicesAccount)", "AKIAIOSFODNN7EXAMPLE", "ap-east-1", new Uri("https://sts.ap-east-1.amazonaws.com/"));

    [Theory]
    [InlineData("us-east-1", "aws", "us-east-1")]
    [InlineData("ap-east-1", "aws", "us-east-1")]
    [InlineData("me-south-1", "aws", "us-east-1")]
    [InlineData("il-central-1", "aws", "us-east-1")]
    [InlineData("cn-north-1", "aws-cn", "cn-north-1")]
    [InlineData("cn-northwest-1", "aws-cn", "cn-north-1")]
    [InlineData("us-gov-east-1", "aws-us-gov", "us-gov-west-1")]
    [InlineData("us-gov-west-1", "aws-us-gov", "us-gov-west-1")]
    [InlineData("us-iso-east-1", null, null)]
    [InlineData("eusc-de-east-1", null, null)]
    [InlineData("", null, null)]
    [InlineData(null, null, null)]
    public void Partition_AndItsDefaultStsRegion(string region, string partition, string defaultRegion)
    {
        AwsEndpoints.Partition(region).ShouldBe(partition);
        AwsEndpoints.PartitionDefaultRegion(region).ShouldBe(defaultRegion);
    }

    [Fact]
    public void SecretDoesNotMatch_NamesTheSecret_AndTheFacts()
    {
        AwsKeyVerdicts.SecretDoesNotMatch(Check).ShouldBe("AWS rejected the secret key of account 'ops' (id 9, AmazonWebServicesAccount): SignatureDoesNotMatch, so the Secret Access Key does not belong to its access key ID. Enter the secret key issued with that access key, or create a new key pair (access key ****MPLE, a long-term key (AKIA); region ap-east-1; STS https://sts.ap-east-1.amazonaws.com/).");
    }

    [Fact]
    public void UnknownAccessKey_AfterThePartitionCheck_NamesThePartitionChecked()
    {
        AwsKeyVerdicts.UnknownAccessKey(Check, "aws", new Uri("https://sts.us-east-1.amazonaws.com/")).ShouldBe("AWS does not recognize the access key ID of account 'ops' (id 9, AmazonWebServicesAccount): InvalidClientTokenId, and the aws partition's STS https://sts.us-east-1.amazonaws.com/ does not know it either. The key was deleted, deactivated or mistyped, or belongs to another AWS partition (aws, aws-cn, aws-us-gov). Enter an active access key of the aws partition (access key ****MPLE, a long-term key (AKIA); region ap-east-1; STS https://sts.ap-east-1.amazonaws.com/).");
    }

    // Asked of the partition's default STS directly (the account's Test connection), there is nothing more to cross-check.
    [Fact]
    public void UnknownAccessKey_AtThePartitionsStsItself_NamesItsPartition()
    {
        var check = new AwsKeyCheck("this account", "AKIAIOSFODNN7EXAMPLE", "us-east-1", new Uri("https://sts.amazonaws.com/"));

        AwsKeyVerdicts.UnknownAccessKey(check).ShouldBe("AWS does not recognize the access key ID of this account: InvalidClientTokenId. The key was deleted, deactivated or mistyped, or belongs to another AWS partition (aws, aws-cn, aws-us-gov). Enter an active access key of the aws partition (access key ****MPLE, a long-term key (AKIA); region us-east-1; STS https://sts.amazonaws.com/).");
    }

    [Theory]
    [InlineData("SignatureDoesNotMatch", true)]
    [InlineData("InvalidClientTokenId", true)]
    [InlineData("AccessDenied", false)]
    [InlineData("ExpiredToken", false)]
    public void ForRefusal_OnlyTheKeyCodesGetAKeyVerdict(string code, bool keyVerdict)
    {
        (AwsKeyVerdicts.ForRefusal(code, Check) != null).ShouldBe(keyVerdict);
    }

    [Fact]
    public void TemporaryKeyWithoutSessionToken_SaysItNeedsItsSessionToken()
    {
        AwsKeyVerdicts.TemporaryKeyWithoutSessionToken("this account", "ASIAQWERTYUIOP12WXYZ").ShouldBe("the Access Key ID of this account is a temporary key (ASIA, ****WXYZ), which AWS accepts only with the session token issued with it, and Squid stores no session token. Use a long-term access key (AKIA) of an IAM user, or an AWS role or OIDC account for temporary credentials.");
    }

    [Theory]
    [InlineData("ASIAQWERTYUIOP12WXYZ", null, true)]
    [InlineData("ASIAQWERTYUIOP12WXYZ", "", true)]
    [InlineData("ASIAQWERTYUIOP12WXYZ", "session", false)]
    [InlineData("AKIAQWERTYUIOP12WXYZ", null, false)]
    [InlineData("asiaqwertyuiop12wxyz", null, false)]
    [InlineData(null, null, false)]
    public void IsTemporaryKeyWithoutSessionToken(string accessKey, string sessionToken, bool expected)
    {
        AwsKeyVerdicts.IsTemporaryKeyWithoutSessionToken(new AwsSigningCredentials(accessKey, "secret", sessionToken)).ShouldBe(expected);
    }

    [Theory]
    [InlineData("AKIAIOSFODNN7EXAMPLE", "access key ****MPLE, a long-term key (AKIA); region ap-east-1; STS https://sts.ap-east-1.amazonaws.com/")]
    [InlineData("ASIAIOSFODNN7EXAMPLE", "access key ****MPLE, a temporary key (ASIA); region ap-east-1; STS https://sts.ap-east-1.amazonaws.com/")]
    [InlineData("wJalrXUtnFEMI/K7MDENG", "access key ****DENG, not an AWS access key ID (those start with AKIA or ASIA); region ap-east-1; STS https://sts.ap-east-1.amazonaws.com/")]
    [InlineData("abc", "access key ****, not an AWS access key ID (those start with AKIA or ASIA); region ap-east-1; STS https://sts.ap-east-1.amazonaws.com/")]
    [InlineData(null, "region ap-east-1; STS https://sts.ap-east-1.amazonaws.com/")]
    public void Facts_ShowOnlyTheKeyTypeAndItsLastFourCharacters(string accessKey, string expected)
    {
        var facts = AwsKeyVerdicts.Facts(Check with { AccessKeyId = accessKey });

        facts.ShouldBe(expected);
        if (accessKey is { Length: > 4 }) facts.ShouldNotContain(accessKey);
    }
}
