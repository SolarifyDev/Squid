using System.Text.RegularExpressions;
using Squid.Core.Services.Publishing.Inspectors.Stack;

namespace Squid.Core.Services.Publishing.Inspectors.DotNet;

/// <summary>The hosts a .NET project takes packages from beside the public one. Only the host is ever returned, because the rest may hold a password.</summary>
internal static class NuGetSources
{
    private static readonly string[] Public = ["api.nuget.org", "www.nuget.org", "nuget.org"];

    private static readonly Regex Entry = StackRules.Pattern(@"<add\s[^>]*", RegexOptions.IgnoreCase);
    private static readonly Regex Attribute = StackRules.Pattern(@"\s(?<name>key|value)\s*=\s*(?:""(?<text>[^""]*)""|'(?<text>[^']*)')", RegexOptions.IgnoreCase);
    private static readonly Regex OfProject = StackRules.Pattern(@"<Restore(?:Additional\w*)?Sources[^>]*>(?<list>[^<]*)", RegexOptions.IgnoreCase);

    public static IEnumerable<(string Host, int Line)> OfSettings(string text)
    {
        var entries = Entry.Matches(text).Select(e => (Of: AttributesOf(e.Value), Line: text.AsSpan(0, e.Index).Count('\n') + 1)).ToList();
        var switchedOff = entries.Where(e => string.Equals(e.Of["value"], "true", StringComparison.OrdinalIgnoreCase)).Select(e => e.Of["key"]).ToHashSet(StringComparer.OrdinalIgnoreCase);

        return entries.Where(e => !switchedOff.Contains(e.Of["key"])).Select(e => (HostOf(e.Of["value"].Trim()), e.Line)).Where(IsPrivate);
    }

    private static Dictionary<string, string> AttributesOf(string entry)
    {
        var found = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["key"] = "", ["value"] = "" };

        foreach (Match attribute in Attribute.Matches(entry)) found[attribute.Groups["name"].Value] = attribute.Groups["text"].Value;

        return found;
    }

    public static IEnumerable<(string Host, int Line)> OfProjectFile(string text) => ManifestReader.Matches(OfProject, text).SelectMany(m => m.Match.Groups["list"].Value.Split(';').Select(address => (HostOf(address.Trim()), m.Line))).Where(IsPrivate);

    private static bool IsPrivate((string Host, int Line) found) => found.Host != null && !Public.Contains(found.Host);

    private static string HostOf(string address) => Uri.TryCreate(address, UriKind.Absolute, out var uri) && uri.Scheme is ("http" or "https") ? uri.Host : null;
}
