using Squid.Core.Services.Packages.Storage.Exceptions;

namespace Squid.Core.Services.Packages.Storage.Providers.Database;

/// <summary>The keys the database store keeps. It has no folders to escape from, so the rules only keep keys readable, comparable and the same shape as every other store's.</summary>
public static class DatabaseBlobKey
{
    /// <summary>The longest key; the same as the width of the key column.</summary>
    public const int MaxLength = 1024;

    public static void EnsureValid(string key)
    {
        EnsureShape(key, key);

        if (key.Length > MaxLength)
            throw new InvalidPackageBlobKeyException(key, $"it is longer than {MaxLength} characters");

        if (key.StartsWith('/'))
            throw new InvalidPackageBlobKeyException(key, "it is an absolute path; keys are relative");

        EnsureSegments(key);
    }

    /// <summary>A prefix may stop part-way through a name, end with '/', or be empty (every key).</summary>
    public static void EnsurePrefixValid(string prefix)
    {
        if (string.IsNullOrEmpty(prefix)) return;

        EnsureShape(prefix, prefix);
    }

    /// <summary>True for the store test's own probe keys, which a listing leaves out.</summary>
    public static bool IsProbe(string key) => key.StartsWith(PackageBlobStoreProbe.KeyPrefix, StringComparison.Ordinal);

    private static void EnsureShape(string value, string reported)
    {
        if (string.IsNullOrEmpty(value))
            throw new InvalidPackageBlobKeyException(reported, "it is empty");

        if (value.Contains('\\'))
            throw new InvalidPackageBlobKeyException(reported, "it contains a backslash; keys are separated with '/'");

        if (value.Any(char.IsControl))
            throw new InvalidPackageBlobKeyException(reported, "it contains a control character");
    }

    private static void EnsureSegments(string key)
    {
        var segments = key.Split('/');

        if (segments.Any(s => s.Length == 0))
            throw new InvalidPackageBlobKeyException(key, "it has an empty segment");

        if (segments.Any(s => s is "." or ".."))
            throw new InvalidPackageBlobKeyException(key, "it has a '.' or '..' segment");
    }
}
