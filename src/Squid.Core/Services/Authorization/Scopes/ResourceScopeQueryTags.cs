namespace Squid.Core.Services.Authorization.Scopes;

/// <summary>SQL comments marking the reads role scopes add, so they can be told apart in logs and counted in tests.</summary>
public static class ResourceScopeQueryTags
{
    public const string Resolver = "resource-scope-resolver";

    public const string Visibility = "resource-scope-visibility";

    public const string ProjectAccess = "resource-scope-project-access";
}
