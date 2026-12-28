namespace Squid.Core.Services.Git;

/// <summary>Files that look like they hold a secret. The same names the web page leaves out of a folder somebody drops on it (packFolder.ts in SquidWeb).</summary>
public static class GitSecretFiles
{
    private static readonly string[] Folders = [".aws", ".ssh"];
    private static readonly string[] Names = [".env", ".npmrc", ".pypirc"];
    private static readonly string[] Beginnings = [".env.", "id_rsa"];
    private static readonly string[] Endings = [".pem", ".key"];
    private static readonly string[] Templates = [".env.example", ".env.sample"];

    // More names, of files an app may well need: a snapshot keeps them, but nobody is shown what is in them.
    private static readonly string[] PrivateFolders = [".kube", ".gnupg", ".azure", ".git", "gcloud"];
    private static readonly string[] PrivateNames = [".netrc", "_netrc", ".git-credentials", ".dockercfg", ".pgpass", ".my.cnf", ".htpasswd", ".vault-token", ".terraformrc", ".s3cfg", ".boto", "credentials", "credentials.json", "secrets.json"];
    private static readonly string[] PrivateBeginnings = [".env", "id_"];
    private static readonly string[] PrivateParts = ["pem", "key", "pfx", "p12", "p8", "ppk", "jks", "keystore", "kdbx", "ovpn", "env", "tfstate", "tfvars"];

    public static bool Matches(string path)
    {
        var parts = path.ToLowerInvariant().Split('/');

        return parts.SkipLast(1).Any(Folders.Contains) || IsSecretName(parts[^1]);
    }

    /// <summary>Whether the file may hold a secret, for a reader that shows files to somebody or to a model. Wider than <see cref="Matches"/>, which decides what an app is published without: a file too many costs nothing here.</summary>
    public static bool MayHoldSecret(string path)
    {
        var parts = path.ToLowerInvariant().Split('/').Select(p => p.Trim().TrimEnd('.')).ToArray();

        return Matches(string.Join('/', parts)) || parts.SkipLast(1).Any(PrivateFolders.Contains) || IsPrivateName(parts[^1]) || IsDockerSignIn(parts);
    }

    private static bool IsPrivateName(string name)
    {
        if (Templates.Contains(name)) return false;

        return PrivateNames.Contains(name) || name.Contains("kubeconfig") || PrivateBeginnings.Any(b => name.StartsWith(b, StringComparison.Ordinal)) || name.Split('.').Skip(1).Any(PrivateParts.Contains);
    }

    private static bool IsDockerSignIn(string[] parts) => parts.Length > 1 && parts[^2] == ".docker" && parts[^1] == "config.json";

    private static bool IsSecretName(string name)
        => !Templates.Contains(name) && (Names.Contains(name) || Beginnings.Any(b => name.StartsWith(b, StringComparison.Ordinal)) || Endings.Any(e => name.EndsWith(e, StringComparison.Ordinal)));
}
