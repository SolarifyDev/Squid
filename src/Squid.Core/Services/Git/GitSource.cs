using System.Text;

namespace Squid.Core.Services.Git;

/// <summary>What to read. <paramref name="Reference"/> can be a short branch or tag name, a full commit, or a full refs/heads/ reference to require a branch. If omitted, use the default branch.</summary>
public sealed record GitSource(string Url, string Reference = null, GitCredential Credential = null);

/// <summary>A class, not a record: a generated ToString would print the password into any log it reaches.</summary>
public sealed class GitCredential(string username, string password)
{
    internal string AuthorizationHeader { get; } = "Authorization: Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"{username}:{password}"));
}
