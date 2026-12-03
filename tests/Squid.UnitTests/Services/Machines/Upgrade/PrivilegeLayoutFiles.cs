using System.Linq;
using System.IO;
using System.Text.RegularExpressions;

namespace Squid.UnitTests.Services.Machines.Upgrade;

/// <summary>
/// Locates and extracts the three artefacts of the Linux Tentacle least-privilege layout
/// (upgrade-priv helper, package-install helper, sudoers file) from their SSOT resources and from
/// the copies embedded in <c>deploy/scripts/install-tentacle.sh</c>.
/// </summary>
internal static class PrivilegeLayoutFiles
{
    public const string UpgradePrivDelimiter = "PRIV_EOF";
    public const string PackageInstallDelimiter = "HELPER_EOF";
    public const string SudoersDelimiter = "SUDOERS_EOF";

    public static string RepoRoot { get; } = FindRepoRoot();

    public static string InstallScriptPath => Path.Combine(RepoRoot, "deploy", "scripts", "install-tentacle.sh");

    public static string InstallScript => File.ReadAllText(InstallScriptPath);

    public static string ResourcePath(string name) => Path.Combine(RepoRoot, "src", "Squid.Core", "Resources", "Upgrade", name);

    public static string UpgradePrivResource => File.ReadAllText(ResourcePath("squid-tentacle-upgrade-priv.sh"));

    public static string PackageInstallResource => File.ReadAllText(ResourcePath("squid-tentacle-package-install.sh"));

    public static string SudoersResource => File.ReadAllText(ResourcePath("squid-tentacle-sudoers.txt"));

    /// <summary>The text between <c>&lt;&lt;[']DELIM[']</c> and the terminator line, with the final newline kept.</summary>
    public static string ExtractHeredoc(string script, string delimiter)
    {
        var match = Regex.Match(script, $@"<<'?{delimiter}'?\n(.*?\n)?{delimiter}\n", RegexOptions.Singleline);

        if (!match.Success)
            throw new InvalidOperationException($"Could not locate the <<{delimiter} ... {delimiter} heredoc.");

        return match.Groups[1].Value;
    }

    /// <summary>Expands the shell variables a real install resolves, as the installer's unquoted heredoc would.</summary>
    public static string RenderSudoers(string body, string serviceUser = "squid-tentacle", string stateDir = "/var/lib/squid-tentacle") => body
        .Replace("${SERVICE_USER}", serviceUser, StringComparison.Ordinal)
        .Replace("${STATE_DIR}", stateDir, StringComparison.Ordinal)
        .Replace("${PACKAGE_INSTALL_HELPER}", Squid.Core.Services.Machines.Upgrade.Methods.LinuxPackageInstallHelper.FilePath, StringComparison.Ordinal)
        .Replace("${UPGRADE_PRIV_HELPER}", Squid.Core.Services.Machines.Upgrade.Methods.LinuxUpgradePrivHelper.FilePath, StringComparison.Ordinal);

    /// <summary>The command part (after <c>NOPASSWD: </c>) of every rule line.</summary>
    public static List<string> RuleCommands(string body) => body.Split('\n')
        .Where(l => !l.TrimStart().StartsWith("#", StringComparison.Ordinal) && l.Contains("NOPASSWD: ", StringComparison.Ordinal))
        .Select(l => l[(l.IndexOf("NOPASSWD: ", StringComparison.Ordinal) + "NOPASSWD: ".Length)..])
        .ToList();

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);

        while (dir != null && !Directory.Exists(Path.Combine(dir.FullName, "deploy", "scripts")))
            dir = dir.Parent;

        return dir?.FullName ?? throw new InvalidOperationException("Could not locate repo root (no directory containing deploy/scripts/).");
    }
}
