using System.Text.RegularExpressions;
using Squid.Core.Services.Publishing.Inspectors.Stack;

namespace Squid.Core.Services.Publishing.Inspectors.Python;

/// <summary>The hosts a Python project takes packages from that not everybody can: another index than the public ones, or an address with a login. Only the host is ever returned, because the rest may hold a password.</summary>
internal static class PythonIndexes
{
    // Python's own, its public mirrors, and the one of PyTorch, which many projects name.
    private static readonly string[] Public = ["pypi.org", "files.pythonhosted.org", "download.pytorch.org", "pypi.tuna.tsinghua.edu.cn", "mirrors.aliyun.com"];

    // Where a TOML file names an index: the table, and the name of the value in it.
    private static readonly string[] TablesWithUrl = ["tool.uv.index", "tool.poetry.source", "index"];
    private static readonly string[] TablesWithIndexUrl = ["", "pip", "tool.uv", "tool.uv.pip"];

    private static readonly Regex Option = StackRules.Pattern(@"^\s*(?:-i|-f|--index-url|--extra-index-url|--find-links)[\s=]+[""']?(?<address>https?://[^\s""']+)");
    private static readonly Regex Table = StackRules.Pattern(@"^\s*\[{1,2}\s*(?<name>[A-Za-z0-9_.-]+)\s*\]{1,2}");
    private static readonly Regex Value = StackRules.Pattern(@"^\s*(?<name>[A-Za-z-]+)\s*=");
    private static readonly Regex Address = StackRules.Pattern(@"https?://[^\s""',\]]+");

    // An address of one package, anywhere in the line. "git@" is how every host of Git names the user, with a key only the author has.
    private static readonly Regex Login = StackRules.Pattern(@"https?://[^\s/""']+@(?<host>[A-Za-z0-9.-]+)|git\+ssh://(?:[^\s/@""']+@)?(?<host>[A-Za-z0-9.-]+)");
    private static readonly Regex Comment = StackRules.Pattern(@"^\s*#");

    public static IEnumerable<(string Host, int Line)> OfRequirements(string text)
    {
        var named = ManifestReader.Matches(Option, text).Select(m => (HostOf(m.Match.Groups["address"].Value), m.Line)).Where(IsPrivate);

        return named.Concat(WithLogin(text));
    }

    public static IEnumerable<(string Host, int Line)> OfToml(string text) => NamedInToml(text).Where(IsPrivate).Concat(WithLogin(text));

    private static IEnumerable<(string Host, int Line)> NamedInToml(string text)
    {
        var table = "";
        var lines = text.Split('\n');

        for (var i = 0; i < lines.Length; i++)
        {
            if (Table.Match(lines[i]) is { Success: true } header) table = header.Groups["name"].Value;
            if (!NamesAnIndex(table, Value.Match(lines[i]).Groups["name"].Value)) continue;

            foreach (var address in Address.Matches(lines[i]).Select(m => m.Value)) yield return (HostOf(address), i + 1);
        }
    }

    private static bool NamesAnIndex(string table, string value) => value switch
    {
        "url" => TablesWithUrl.Contains(table),
        "index-url" or "extra-index-url" or "find-links" => TablesWithIndexUrl.Contains(table),
        _ => false
    };

    private static IEnumerable<(string Host, int Line)> WithLogin(string text) => ManifestReader.Matches(Login, text, Comment).Select(m => (m.Match.Groups["host"].Value.ToLowerInvariant(), m.Line));

    private static bool IsPrivate((string Host, int Line) found) => found.Host != null && !Public.Contains(found.Host);

    private static string HostOf(string address) => Uri.TryCreate(address, UriKind.Absolute, out var uri) ? uri.Host : null;
}
