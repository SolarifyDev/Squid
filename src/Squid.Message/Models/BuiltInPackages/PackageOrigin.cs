namespace Squid.Message.Models.BuiltInPackages;

/// <summary>Where a version of a built-in package came from, as stored next to it.</summary>
public sealed record PackageOrigin
{
    /// <summary>One of <see cref="PackageOriginKinds"/>.</summary>
    public string Kind { get; init; }

    /// <summary>The repository it was fetched from, without a credential, with the branch, tag or commit it was found by and the folder; null for a file somebody sent.</summary>
    public string Repository { get; init; }

    public string Reference { get; init; }

    public string Folder { get; init; }

    /// <summary>The commit it was built from, in lower case; null when none was given.</summary>
    public string Commit { get; init; }

    /// <summary>The file this describes. A server that does not know about origins can overwrite a version and leave the old one behind: it then names another file and counts for nothing.</summary>
    public string Sha256 { get; init; }
}

public static class PackageOriginKinds
{
    /// <summary>Somebody sent the file.</summary>
    public const string Upload = "upload";

    /// <summary>Squid fetched it from a repository, so its commit is a fact and not a claim.</summary>
    public const string Git = "git";
}
