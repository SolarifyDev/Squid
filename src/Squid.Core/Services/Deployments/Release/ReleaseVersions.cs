namespace Squid.Core.Services.Deployments.Release;

/// <summary>The version the release form suggests for a channel's next release: its latest release's version, any pre-release tag dropped, with the last number raised by one.</summary>
public static class ReleaseVersions
{
    /// <summary>
    /// "1.4.2" → "1.4.3", "2.0-beta.1" → "2.1"; null when there is no latest version or it is not two or more plain numbers before any '-'
    /// (a build suffix "1.0+abc", a 'v' prefix, a single number), as the release form leaves the version empty then.
    /// </summary>
    public static string NextAfter(string latest)
    {
        if (string.IsNullOrWhiteSpace(latest)) return null;

        var parts = latest.Split('-')[0].Split('.');

        if (parts.Length < 2 || !parts.All(IsPlainNumber)) return null;

        var numbers = parts.Select(long.Parse).ToArray();

        numbers[^1]++;

        return string.Join('.', numbers);
    }

    private static bool IsPlainNumber(string part) => part.Length > 0 && part.Length <= 18 && part.All(char.IsAsciiDigit);
}
