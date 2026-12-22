namespace Squid.Message.Constants;

/// <summary>The kinds of resource type catalog (<c>GET api/v2/resource-types/{kind}</c>). A kind is a contract: renaming one breaks its callers.</summary>
public static class ResourceTypeKinds
{
    public const string Accounts = "accounts";

    public const string Feeds = "feeds";
}

/// <summary>The <c>see</c> hints of the messages whose fields a resource type catalog describes.</summary>
public static class ResourceTypeHints
{
    public const string DescribeAccounts = "Before filling accountType and credentials: squid_describe_resource_type with kind accounts (REST: GET /api/v2/resource-types/accounts).";

    public const string DescribeFeeds = "Before filling feedType, its fields and properties: squid_describe_resource_type with kind feeds (REST: GET /api/v2/resource-types/feeds).";
}
