using System.Text.RegularExpressions;

namespace Squid.CloudAuth.Aws;

/// <summary>
/// Regional service endpoints of the AWS partitions Squid signs for natively: the standard partition (amazonaws.com),
/// China (cn-*, amazonaws.com.cn) and GovCloud (us-gov-*, amazonaws.com). These are the hosts AWS CLI v2 uses, e.g.
/// <c>aws eks get-token</c> presigns against <c>sts.&lt;region&gt;.amazonaws.com[.cn]</c>. Any other partition (ISO,
/// ISO-B, European Sovereign Cloud, a region not yet known) returns null, and callers keep using the AWS CLI there.
/// </summary>
public static partial class AwsEndpoints
{
    public static bool IsSupported(string region) => DnsSuffix(region) != null;

    /// <summary>The partition of a region (<c>aws</c>, <c>aws-cn</c>, <c>aws-us-gov</c>), or null for one Squid does not sign for.</summary>
    public static string Partition(string region)
    {
        if (string.IsNullOrEmpty(region)) return null;
        if (ChinaRegion().IsMatch(region)) return "aws-cn";
        if (GovCloudRegion().IsMatch(region)) return "aws-us-gov";

        return StandardRegion().IsMatch(region) ? "aws" : null;
    }

    /// <summary>
    /// The region of the partition's default STS endpoint, which every AWS account of the partition has enabled (unlike an
    /// opt-in region such as ap-east-1): us-east-1, cn-north-1 or us-gov-west-1; null for a region Squid does not sign for.
    /// </summary>
    public static string PartitionDefaultRegion(string region) => Partition(region) switch
    {
        "aws" => "us-east-1",
        "aws-cn" => "cn-north-1",
        "aws-us-gov" => "us-gov-west-1",
        _ => null
    };

    public static Uri ServiceUri(string service, string region)
    {
        var suffix = DnsSuffix(region) ?? throw new NotSupportedException($"AWS region '{region}' is not in a partition Squid signs for natively (aws, aws-cn, aws-us-gov).");

        return new Uri($"https://{service}.{region}.{suffix}/");
    }

    private static string DnsSuffix(string region)
    {
        if (string.IsNullOrEmpty(region)) return null;
        if (ChinaRegion().IsMatch(region)) return "amazonaws.com.cn";
        if (GovCloudRegion().IsMatch(region) || StandardRegion().IsMatch(region)) return "amazonaws.com";

        return null;
    }

    [GeneratedRegex("^cn-[a-z]+-[0-9]+$")]
    private static partial Regex ChinaRegion();

    [GeneratedRegex("^us-gov-[a-z]+-[0-9]+$")]
    private static partial Regex GovCloudRegion();

    [GeneratedRegex("^(us|eu|ap|sa|ca|me|af|il|mx)-[a-z]+-[0-9]+$")]
    private static partial Regex StandardRegion();
}
