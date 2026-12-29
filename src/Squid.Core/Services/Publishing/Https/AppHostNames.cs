using System.Text.RegularExpressions;
using Squid.Core.Utils;

namespace Squid.Core.Services.Publishing.Https;

/// <summary>What an app may be called under the domain of its server.</summary>
public static class AppHostNames
{
    private const int MaxNameLength = 40;
    private const int MaxEnvironmentLength = 20;

    // The name the domain itself is checked with.
    private const string Taken = "squid-check";

    // A name service that makes names from IP addresses takes the first four numbers it finds, so such a name would lead to somebody else.
    private static readonly Regex LooksLikeAnAddress = new(@"(?:^|-)\d{1,3}(?:-\d{1,3}){3}(?:-|\z)", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>The names to try, the nicest first. Nobody else can have the last one.</summary>
    public static IReadOnlyList<string> For(string appName, string packageId, string environmentName, int projectId, int environmentId, string domain)
    {
        var name = new[] { appName, packageId }.Select(n => Label(n, MaxNameLength)).FirstOrDefault(n => n.Length > 0 && n != Taken && !LooksLikeAnAddress.IsMatch(n)) ?? "app";
        var environment = Label(environmentName, MaxEnvironmentLength);
        var labels = new List<string> { name };

        if (environment.Length > 0 && !LooksLikeAnAddress.IsMatch($"{name}-{environment}")) labels.Add($"{name}-{environment}");

        labels.Add($"app-p{projectId}-e{environmentId}");

        return labels.Select(l => $"{l}.{domain}").ToList();
    }

    private static string Label(string text, int length)
    {
        var slug = SlugGenerator.Generate(text);

        return (slug.Length > length ? slug[..length] : slug).Trim('-');
    }
}
