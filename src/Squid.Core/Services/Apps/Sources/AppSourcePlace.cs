using Squid.Core.Services.Git;

namespace Squid.Core.Services.Apps.Sources;

/// <summary>Where an app is fetched from: the page address, and the repository in it, which an access token is for. Null <paramref name="Address"/>: nothing was found there.</summary>
public sealed record AppSourcePlace(string Address, string Repository)
{
    /// <summary>The place of an address <see cref="GitAddress"/> reads; null for null.</summary>
    public static AppSourcePlace Of(string address) => GitAddress.TryRead(address, out var read) ? new AppSourcePlace(address, RepositoryOf(new Uri(read.Url))) : null;

    // An access token goes only to an equal one, so what is written in different ways and means the same is written in one way. The case of the path stays: on some hosts it tells two repositories apart.
    private static string RepositoryOf(Uri url) => WithoutSuffix(url.GetLeftPart(UriPartial.Authority) + string.Concat(url.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(part => "/" + Uri.EscapeDataString(Uri.UnescapeDataString(part)))));

    // GitLab asks for the name with ".git", so one repository has two addresses.
    private static string WithoutSuffix(string url) => url.EndsWith(".git", StringComparison.OrdinalIgnoreCase) ? url[..^4] : url;
}

/// <summary>What became of the access token of an app that exists.</summary>
public enum AppSourceTokenChange { None, Remembered, Dropped, NotKept }
