using System.Text.Json;

namespace Squid.Core.Services.Publishing.Inspectors;

/// <summary>What a build has to know of a <c>package.json</c>. The commands and package names are its author's text: they are compared, never passed on.</summary>
internal sealed record PackageJson(IReadOnlyDictionary<string, string> Scripts, IReadOnlySet<string> DevelopmentPackages, bool HasDependencies, string DeclaredManager)
{
    private static readonly PackageJson Nothing = new(new Dictionary<string, string>(), new HashSet<string>(), false, null);

    /// <summary>A file that is not valid JSON says nothing.</summary>
    public static PackageJson Read(string text, IReadOnlyCollection<string> knownScripts, IReadOnlyCollection<string> knownManagers)
    {
        try
        {
            using var document = JsonDocument.Parse(text);

            var root = document.RootElement;

            return root.ValueKind != JsonValueKind.Object ? Nothing : new PackageJson(ScriptsOf(root, knownScripts), NamesIn(root, "devDependencies"), NamesIn(root, "dependencies").Count > 0 || NamesIn(root, "devDependencies").Count > 0, ManagerOf(root, knownManagers));
        }
        // An invalid UTF-16 surrogate in a string makes reading it throw InvalidOperationException rather than JsonException.
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return Nothing;
        }
    }

    private static Dictionary<string, string> ScriptsOf(JsonElement root, IReadOnlyCollection<string> known)
    {
        if (!root.TryGetProperty("scripts", out var scripts) || scripts.ValueKind != JsonValueKind.Object) return [];

        return known.Where(name => scripts.TryGetProperty(name, out var script) && script.ValueKind == JsonValueKind.String).ToDictionary(name => name, name => scripts.GetProperty(name).GetString(), StringComparer.Ordinal);
    }

    private static HashSet<string> NamesIn(JsonElement root, string section) => root.TryGetProperty(section, out var names) && names.ValueKind == JsonValueKind.Object ? names.EnumerateObject().Select(n => n.Name).ToHashSet(StringComparer.Ordinal) : [];

    // "pnpm@9.1.0+sha512…"
    private static string ManagerOf(JsonElement root, IReadOnlyCollection<string> known)
    {
        if (!root.TryGetProperty("packageManager", out var declared) || declared.ValueKind != JsonValueKind.String) return null;

        var name = declared.GetString().Split('@')[0];

        return known.FirstOrDefault(k => k == name);
    }
}
