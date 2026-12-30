using System.Text;

namespace Squid.Core.Services.Git;

/// <summary>What to read. <paramref name="Reference"/> is a short branch or tag name, or a full commit. If omitted, use the default branch.</summary>
public sealed record GitSource(string Url, string Reference = null, GitCredential Credential = null)
{
    /// <summary>Treat the reference as a short branch name and fail if that branch no longer exists.</summary>
    public bool RequireBranch { get; init; }

    /// <summary>For an address typed by somebody who may not look into the server's network: only public addresses are reached, and hosts an administrator trusts.</summary>
    public bool PublicOnly { get; init; }

    /// <summary>When true, requests a blobless partial fetch (<c>--filter=blob:none</c>) when supported by the remote (for commit/tree/path-diff inspection).</summary>
    public bool OmitBlobs { get; init; }
}

/// <summary>A class, not a record: a generated ToString would print the password into any log it reaches.</summary>
public sealed class GitCredential(string username, string password)
{
    internal string AuthorizationHeader { get; } = "Authorization: Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"{username}:{password}"));
}
