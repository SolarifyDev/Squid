using Squid.Core.Services.Git;

namespace Squid.Core.Services.Apps.Sources;

/// <summary>Where an app is fetched from: the page address, and the repository in it, which an access token is for. Null <paramref name="Address"/>: nothing was found there.</summary>
public sealed record AppSourcePlace(string Address, string Repository)
{
    /// <summary>The place of an address <see cref="GitAddress"/> reads; null for null.</summary>
    public static AppSourcePlace Of(string address) => GitAddress.TryRead(address, out var read) ? new AppSourcePlace(address, WithoutSuffix(read.Url)) : null;

    // GitLab asks for the name with ".git", so one repository has two addresses.
    private static string WithoutSuffix(string url) => url.EndsWith(".git", StringComparison.OrdinalIgnoreCase) ? url[..^4] : url;
}

/// <summary>What became of the access token of an app that exists.</summary>
public enum AppSourceTokenChange { None, Remembered, Dropped }
