namespace Squid.Core.Services.Git;

/// <summary>The user name that goes with an access token when the token has none of its own.</summary>
public static class GitTokenUsers
{
    private const string Default = "oauth2";

    // GitHub ignores the name and GitLab takes any. Bitbucket takes only its own for a token.
    private static readonly Dictionary<string, string> ByHost = new(StringComparer.OrdinalIgnoreCase) { ["bitbucket.org"] = "x-token-auth" };

    public static string For(string repository) => ByHost.GetValueOrDefault(new Uri(repository).IdnHost, Default);
}
