namespace Squid.Message.Models.Apps;

/// <summary>Where a run gets what it publishes, and once it was fetched, what that was.</summary>
public sealed record AppSetupSourceDto
{
    /// <summary>The address that was given, without a user name, password, query or fragment.</summary>
    public string Address { get; init; }

    /// <summary>Nobody named the package, so Squid chose a name after the repository that is nobody else's.</summary>
    public bool PackageNamedBySquid { get; init; }

    /// <summary>The branch, tag or commit; null until it was fetched, and everything below is empty.</summary>
    public string Reference { get; init; }

    /// <summary>The folder of the repository; null for all of it.</summary>
    public string Folder { get; init; }

    public string Commit { get; init; }

    /// <summary>Files that look like they hold a secret and were left out; the first ones, <see cref="LeftOutCount"/> says how many there are.</summary>
    public List<string> LeftOut { get; init; } = [];

    public int LeftOutCount { get; init; }

    /// <summary>Symbolic links that lead out of the folder and were left out; the first ones.</summary>
    public List<string> LinksLeftOut { get; init; } = [];

    public int LinksLeftOutCount { get; init; }

    /// <summary>The version was published, but Squid could not keep the access token given with it: the next one asks for it again.</summary>
    public bool AccessTokenNotKept { get; init; }

    /// <summary>The repository has submodules; their files are missing.</summary>
    public bool HasSubmodules { get; init; }

    /// <summary>The repository keeps files in Git LFS; only their pointers were fetched.</summary>
    public bool UsesLfs { get; init; }
}
