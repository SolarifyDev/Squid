namespace Squid.Core.Services.Publishing.Inspectors.Parts;

/// <summary>Paths the project's files write, made relative to the project.</summary>
internal static class PackagePath
{
    /// <summary>The path seen from a folder of the project, without needless dots; <c>.</c> for the project itself, and null for an address or a place outside of it.</summary>
    public static string Join(string folder, string path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.StartsWith('/') || path.IndexOfAny([':', '$', '\\', '~']) >= 0) return null;

        var parts = new List<string>();

        foreach (var part in $"{folder}/{path}".Split('/').Where(p => p is not ("" or ".")))
        {
            if (part != "..") parts.Add(part);
            else if (parts.Count == 0) return null;
            else parts.RemoveAt(parts.Count - 1);
        }

        return parts.Count == 0 ? FileMarkerInspector.RootFolder : string.Join('/', parts);
    }
}
