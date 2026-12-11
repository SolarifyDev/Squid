namespace Squid.Core.Middlewares.SpaceScope;

/// <summary>The request header a caller names its space in. The name is a contract with every client: never rename it.</summary>
public static class SpaceScopeHeaders
{
    public const string SpaceId = "X-Space-Id";
}
