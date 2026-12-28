using System.Text;

namespace Squid.Core.Services.Git;

/// <summary>What to read. <paramref name="Reference"/> is a branch, a tag or a full commit; without one, the repository's default branch.</summary>
public sealed record GitSource(string Url, string Reference = null, GitCredential Credential = null)
{
    /// <summary>For an address typed by somebody who may not look into the server's network: only public addresses are reached, and hosts an administrator trusts.</summary>
    public bool PublicOnly { get; init; }
}

/// <summary>A class, not a record: a generated ToString would print the password into any log it reaches.</summary>
public sealed class GitCredential(string username, string password)
{
    internal string AuthorizationHeader { get; } = "Authorization: Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"{username}:{password}"));
}
