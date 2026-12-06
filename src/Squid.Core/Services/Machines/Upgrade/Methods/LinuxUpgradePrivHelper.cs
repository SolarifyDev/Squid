using System.Reflection;

namespace Squid.Core.Services.Machines.Upgrade.Methods;

/// <summary>
/// The root-owned <c>upgrade-priv</c> helper that <c>install-tentacle.sh</c> writes on the agent host and grants to
/// the service user through a bare-path sudoers rule, together with the embedded SSOT text of everything the
/// least-privilege layout consists of (upgrade-priv helper, sudoers file). The standalone package-install helper is no longer
/// part of it: package installation is a verb of this helper.
/// </summary>
/// <remarks>
/// Why: the service user runs every deployment script, so any sudo grant it holds is a root shell for any
/// deployment script. The old layout granted <c>systemd-run ... *</c> and wildcard apt/dpkg/dnf/mv rules (each one
/// a generic escalation) plus a service-owned dir feeding a root <c>dpkg -i</c>. The helper replaces all of them
/// with fixed verbs and validated arguments; the scope it detaches into runs as the CALLER, never as root.
/// <para>The same bytes are embedded in the upgrade script so an older host is moved onto this layout by its first
/// upgrade under this server. Pinned against the installer and against the script's calls by
/// <c>InstallTentacleSudoersTests</c> / <c>UpgradePrivHelperContractTests</c>.</para>
/// </remarks>
public static class LinuxUpgradePrivHelper
{
    public const string FilePath = "/usr/libexec/squid-tentacle/upgrade-priv";

    /// <summary>Root-owned snapshot dir. Deliberately NOT under the service-owned state dir.</summary>
    public const string RollbackSnapshotDir = "/var/lib/squid-tentacle-rollback";

    private const string ResourcePrefix = "Squid.Core.Resources.Upgrade.";

    public static string UpgradePrivBody => Load("squid-tentacle-upgrade-priv.sh");

    public static string SudoersBody => Load("squid-tentacle-sudoers.txt");

    /// <summary>Embedded text without its final newline, ready to sit inside a heredoc whose terminator line adds one.</summary>
    internal static string ForHeredoc(string body) => body.TrimEnd('\n');

    private static string Load(string name)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(ResourcePrefix + name)
            ?? throw new InvalidOperationException($"Embedded resource '{ResourcePrefix + name}' not found.");

        using var reader = new StreamReader(stream);

        return reader.ReadToEnd();
    }
}
