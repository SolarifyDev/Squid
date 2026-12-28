namespace Squid.Core.Services.Git;

/// <summary>Files that look like they hold a secret. The same names the web page leaves out of a folder somebody drops on it (packFolder.ts in SquidWeb).</summary>
public static class GitSecretFiles
{
    private static readonly string[] Folders = [".aws", ".ssh"];
    private static readonly string[] Names = [".env", ".npmrc", ".pypirc"];
    private static readonly string[] Beginnings = [".env.", "id_rsa"];
    private static readonly string[] Endings = [".pem", ".key"];
    private static readonly string[] Templates = [".env.example", ".env.sample"];

    public static bool Matches(string path)
    {
        var parts = path.ToLowerInvariant().Split('/');

        return parts.SkipLast(1).Any(Folders.Contains) || IsSecretName(parts[^1]);
    }

    private static bool IsSecretName(string name)
        => !Templates.Contains(name) && (Names.Contains(name) || Beginnings.Any(b => name.StartsWith(b, StringComparison.Ordinal)) || Endings.Any(e => name.EndsWith(e, StringComparison.Ordinal)));
}
