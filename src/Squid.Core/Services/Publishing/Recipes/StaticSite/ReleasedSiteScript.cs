using System.Text.RegularExpressions;

namespace Squid.Core.Services.Publishing.Recipes.StaticSite;

public enum SiteScriptState
{
    /// <summary>Not a script that serves a static site.</summary>
    None,
    /// <summary>It serves the site as every new version is served.</summary>
    Current,
    /// <summary>It starts the web server as Squid 1.9.11 to 1.9.17 wrote it.</summary>
    Earlier,
    /// <summary>It does neither, so somebody changed how it serves the site.</summary>
    Changed
}

/// <summary>
/// The script of a static site as a release holds it. A release keeps the script it was made with, and one made by an earlier Squid serves other files than a new version does. The line that starts the web server is
/// all that differs, so that line is exchanged when the release is deployed. What it is exchanged for is taken from the recipe's own script and exists nowhere else.
/// When the recipe serves a site in another way again, a script made until then is an earlier one too and has to be known here.
/// </summary>
public static class ReleasedSiteScript
{
    internal const string EarlierStart = "    \"$IMAGE\" caddy file-server --root /srv --listen \":$CONTAINER_PORT\" >/dev/null \\";

    private const string SiteMark = "SITE_SUB_PATH=";
    private const string ServeVariable = "\"$SERVE_SITE\"";

    private static readonly Lazy<Definition> Recipe = new(ReadRecipe);

    public static SiteScriptState StateOf(string script)
    {
        if (string.IsNullOrEmpty(script)) return SiteScriptState.None;

        var lines = script.Split('\n');

        if (!lines.Any(l => l.StartsWith(SiteMark, StringComparison.Ordinal))) return SiteScriptState.None;
        if (lines.Count(l => l == EarlierStart) == 1) return SiteScriptState.Earlier;

        return Recipe.Value.IsIn(script, lines) ? SiteScriptState.Current : SiteScriptState.Changed;
    }

    /// <summary>The script with its line exchanged. Only for one that is <see cref="SiteScriptState.Earlier"/>.</summary>
    public static string Exchange(string script) => string.Join('\n', script.Split('\n').Select(l => l == EarlierStart ? Recipe.Value.StartOnItsOwn : l));

    private static Definition ReadRecipe()
    {
        var match = Regex.Match(RecipeScript.Load(StaticSiteRecipe.Template), @"^HIDDEN_FILES='(?<files>[^']*)'\n.*?^SERVE_SITE=""\$HIDDEN_FILES""'(?<serve>[^']*)'\n.*?^(?<start>[^\n]*""\$SERVE_SITE""[^\n]*)$", RegexOptions.Multiline | RegexOptions.Singleline);

        if (!match.Success) throw new InvalidOperationException("The static site recipe no longer says how it serves a site where it is looked for.");

        var files = match.Groups["files"].Value;
        var serve = match.Groups["serve"].Value;
        var start = match.Groups["start"].Value;

        return new Definition(files, serve, start, start.Replace(ServeVariable, $"'{files}{serve}'", StringComparison.Ordinal));
    }

    private sealed record Definition(string Files, string Serve, string Start, string StartOnItsOwn)
    {
        public bool IsIn(string script, string[] lines) => lines.Contains(Start) && script.Contains(Files, StringComparison.Ordinal) && script.Contains(Serve, StringComparison.Ordinal);
    }
}
