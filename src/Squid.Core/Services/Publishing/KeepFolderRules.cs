using System.Text.RegularExpressions;

namespace Squid.Core.Services.Publishing;

/// <summary>Which folder of an app's container can be kept. It is only ever where a volume is shown to the container, never a folder of the server.</summary>
public static class KeepFolderRules
{
    public const int MaxLength = 200;

    // It becomes part of an option of docker, so nothing that could end or change one: no comma, colon, quote, space or line break.
    private static readonly Regex Plain = new(@"^(?:/[A-Za-z0-9._-]+)+\z", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly string[] OfTheSystem = ["/proc", "/sys", "/dev", "/etc", "/run", "/var/run", "/bin", "/sbin", "/lib", "/lib64", "/boot", "/usr/bin", "/usr/sbin", "/usr/lib", "/usr/libexec"];

    // Apps often have a folder below these.
    private static readonly string[] TooWide = ["/usr", "/usr/local", "/usr/local/bin", "/usr/local/lib", "/usr/src", "/usr/share", "/var", "/var/lib"];

    /// <summary>Why the folder cannot be kept; null when it can, as far as its name says.</summary>
    public static string ProblemOf(string folder)
    {
        if (string.IsNullOrEmpty(folder) || folder.Length > MaxLength || !Plain.IsMatch(folder) || folder.Split('/').Any(p => p is "." or ".."))
            return "give the full path of a folder in the app's container, such as /app/data, of letters, digits, dots, dashes and underscores";

        if (folder.Split('/').Contains("docker.sock", StringComparer.OrdinalIgnoreCase)) return "Docker's own socket cannot be kept";

        if (OfTheSystem.Any(s => folder == s || folder.StartsWith(s + "/", StringComparison.Ordinal)) || TooWide.Contains(folder))
            return $"'{folder}' belongs to the system in the container. Give the folder the app writes its files to";

        return null;
    }
}
