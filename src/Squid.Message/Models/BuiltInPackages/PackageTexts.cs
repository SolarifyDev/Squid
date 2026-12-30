namespace Squid.Message.Models.BuiltInPackages;

/// <summary>What was read of one stored version of a package: safe to show to somebody who may see the package, and to a model.</summary>
public sealed record PackageTexts
{
    /// <summary>The paths of the files in the package, in the order of the package. Only the first ones of a very large package.</summary>
    public List<string> Names { get; init; } = [];

    /// <summary>How many files the package has.</summary>
    public int FileCount { get; init; }

    public List<PackageTextContent> Files { get; init; } = [];

    /// <summary>The files that were asked for and are not in <see cref="Files"/>.</summary>
    public List<PackageFileNotRead> NotRead { get; init; } = [];
}

/// <summary>One file as text. Its secrets are hidden, and every line is on the line it has in the package.</summary>
public sealed record PackageTextContent(string Path, string Text, int HiddenCount);

/// <summary>A file that was asked for and not read. <see cref="Reason"/> is one of <see cref="PackageFileNotReadReasons"/>.</summary>
public sealed record PackageFileNotRead(string Path, string Reason);

public static class PackageFileNotReadReasons
{
    /// <summary>Its name says it may hold a secret, so it was not opened.</summary>
    public const string MayHoldSecret = "may_hold_secret";

    /// <summary>Its path leads out of the package.</summary>
    public const string OutsidePackage = "outside_package";

    /// <summary>It is a link, or something else that is no file of its own.</summary>
    public const string NotAFile = "not_a_file";

    public const string TooLarge = "too_large";

    /// <summary>Not text in UTF-8.</summary>
    public const string NotText = "not_text";

    /// <summary>Enough other files were read already.</summary>
    public const string OverLimit = "over_limit";

    /// <summary>Its secrets could not be told from the rest in time.</summary>
    public const string NotChecked = "not_checked";

    public const string NotFound = "not_found";
}
