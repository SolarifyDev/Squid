using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Squid.Core.Services.Machines.Upgrade;
using Squid.Core.Services.Machines.Upgrade.Methods;

namespace Squid.UnitTests.Services.Machines.Upgrade;

/// <summary>
/// The sudoers file + root-owned helpers that <c>install-tentacle.sh</c> writes for the in-UI upgrade.
///
/// <para><b>The vulnerability this class pins shut:</b> every deployment script runs as the unprivileged
/// service user, so any sudo grant that user holds is a root shell for any deployment script. The
/// pre-fix file granted <c>systemd-run --scope --collect --quiet *</c> (run ANY command as root),
/// wildcard <c>apt-get install ... squid-tentacle=*</c> / <c>dnf install -y squid-tentacle-*</c> /
/// <c>dnf|yum downgrade</c> (the trailing glob also matches a second argument such as a local
/// <c>.deb</c>/<c>.rpm</c>), <c>mv /tmp/squid-upgrade-status.* ...</c>, a service-user-owned
/// <c>rollback</c> directory feeding a root <c>dpkg -i --force-downgrade</c>, and a
/// <c>chown</c> that follows symlinks in a service-owned directory. The grant is now two
/// root-owned helpers (bare path) plus fixed-argument <c>mkdir</c>/<c>fuser</c>.</para>
///
/// Runtime requirement: <c>visudo</c> — present on Linux CI runners and via Homebrew on macOS. Skipped
/// cleanly where absent (never silently passes on CI).
/// </summary>
public sealed class InstallTentacleSudoersTests
{
    public enum VisudoFlavour { Classic, SudoRs }

    private static readonly string InstallScript = PrivilegeLayoutFiles.InstallScript;

    /// <summary>The only commands the service user may ever be granted, apart from the upgrade-priv helper.</summary>
    private static readonly string[] AllowedFixedCommands =
    {
        "/bin/mkdir -p /var/lib/squid-tentacle",
        "/usr/bin/mkdir -p /var/lib/squid-tentacle",
        "/bin/fuser /var/lib/dpkg/lock-frontend",
        "/usr/bin/fuser /var/lib/dpkg/lock-frontend"
    };

    private static string InstallerSudoersRendered() => PrivilegeLayoutFiles.RenderSudoers(PrivilegeLayoutFiles.ExtractHeredoc(InstallScript, PrivilegeLayoutFiles.SudoersDelimiter));

    /// <summary>
    /// Both real parsers must accept the file: classic sudo, and sudo-rs (Ubuntu 26.04+ default), which
    /// rejects any wildcard inside a command argument. A rejected file is never installed, so a parse
    /// failure silently leaves new hosts with no upgrade privilege at all.
    /// </summary>
    [Theory]
    [InlineData(VisudoFlavour.Classic)]
    [InlineData(VisudoFlavour.SudoRs)]
    public void InstallScript_Sudoers_ValidatesUnderVisudo(VisudoFlavour flavour)
    {
        var visudo = ResolveVisudo(flavour);

        if (visudo == null)
        {
            if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true" && OperatingSystem.IsLinux())
                Assert.Fail($"{flavour} visudo not found on the Linux CI runner — the sudoers file would ship unvalidated against it. Looked in: {string.Join(", ", VisudoCandidates(flavour))}");

            return;
        }

        var rendered = InstallerSudoersRendered();
        var tempPath = Path.Combine(Path.GetTempPath(), $"squid-sudoers-validation-{Guid.NewGuid():N}");
        File.WriteAllText(tempPath, rendered);

        try
        {
            var result = RunProcess(visudo, $"-c -f \"{tempPath}\"");

            result.ExitCode.ShouldBe(0, $"{flavour} visudo ({visudo}) rejected the installer's sudoers file.\nstdout:\n{result.Stdout}\nstderr:\n{result.Stderr}\n\nRendered:\n{rendered}");
        }
        finally
        {
            File.Delete(tempPath);
        }
    }

    [Fact]
    public void InstallerSudoers_GrantsOnlyTheUpgradePrivHelperAndFixedArgumentCommands()
    {
        AssertLeastPrivilege(InstallerSudoersRendered());
    }

    [Fact]
    public void SudoersResource_GrantsOnlyTheUpgradePrivHelperAndFixedArgumentCommands()
    {
        // The server embeds this text to move older hosts onto the layout during an in-UI upgrade.
        AssertLeastPrivilege(PrivilegeLayoutFiles.RenderSudoers(PrivilegeLayoutFiles.SudoersResource));
    }

    /// <summary>
    /// Reproduces the reported vulnerability against the sudoers text that shipped before the fix
    /// (taken from git, so the test proves it would have gone red): the old file must FAIL the
    /// least-privilege assertion, otherwise the assertion proves nothing.
    /// </summary>
    [Fact]
    public void LegacySudoersText_ViolatesLeastPrivilege_SoTheAssertionIsMeaningful()
    {
        const string legacy = """
            sa ALL=(root) NOPASSWD: /bin/systemd-run --scope --collect --quiet *
            sa ALL=(root) NOPASSWD: /usr/bin/systemd-run --scope --collect --quiet *
            sa ALL=(root) NOPASSWD: /usr/bin/dpkg -i --force-downgrade /var/lib/squid-tentacle/rollback/squid-tentacle_*.deb
            sa ALL=(root) NOPASSWD: /usr/bin/apt-get install -y --allow-downgrades squid-tentacle=*
            sa ALL=(root) NOPASSWD: /usr/bin/dnf install -y squid-tentacle-*
            sa ALL=(root) NOPASSWD: /bin/chown sa\:sa /var/lib/squid-tentacle/last-upgrade.json
            """;

        Should.Throw<Exception>(() => AssertLeastPrivilege(legacy));
    }

    [Fact]
    public void InstallScript_UpgradePrivRule_IsABarePathWithoutArguments()
    {
        // No arguments listed = any arguments, on classic sudo AND sudo-rs; the helper validates them
        // itself. 'helper *' would silently never match on sudo-rs < 0.2.13 (it reads '*' literally).
        var lines = PrivilegeLayoutFiles.ExtractHeredoc(InstallScript, PrivilegeLayoutFiles.SudoersDelimiter).Split('\n');

        lines.ShouldContain("${SERVICE_USER} ALL=(root) NOPASSWD: ${UPGRADE_PRIV_HELPER}");
    }

    /// <summary>
    /// An OLD server (1.9.9-1.9.12) calls the standalone package-install helper and then asks for sudo systemd-run. If the
    /// helper layout still granted the helper, such a server would install the NEW package, then fail at the scope hand-off:
    /// new binary on disk, service not restarted, status IN_PROGRESS. Package installation is therefore granted only through
    /// the upgrade-priv verb, which an old server does not call: it fails before changing anything.
    /// </summary>
    [Fact]
    public void HelperLayoutSudoers_DoesNotGrantTheStandalonePackageInstallHelper()
    {
        var installer = PrivilegeLayoutFiles.ExtractHeredoc(InstallScript, PrivilegeLayoutFiles.SudoersDelimiter);

        foreach (var text in new[] { installer, PrivilegeLayoutFiles.SudoersResource })
        {
            PrivilegeLayoutFiles.RuleCommands(PrivilegeLayoutFiles.RenderSudoers(text)).ShouldNotContain(LinuxPackageInstallHelper.FilePath);
            text.ShouldNotContain("PACKAGE_INSTALL_HELPER}", customMessage: "no rule or comment may reintroduce the standalone helper grant");
        }
    }

    [Fact]
    public void InstallScript_HelperLayout_InstallsNoStandaloneHelper_AndRemovesAStaleOne_WhileTheLegacyLayoutStillInstallsIt()
    {
        var helperBranch = InstallScript.IndexOf("if [ \"$PRIVILEGE_LAYOUT\" = \"helper\" ]; then\n    rm -f \"$PACKAGE_INSTALL_HELPER\"", StringComparison.Ordinal);
        var legacyBranch = InstallScript.IndexOf("    else\n    # LEGACY layout: byte-for-byte", StringComparison.Ordinal);
        var standaloneHeredoc = InstallScript.IndexOf("<<'HELPER_EOF'", StringComparison.Ordinal);

        helperBranch.ShouldBeGreaterThan(-1, "a stale standalone helper from an older helper-layout install is removed (it is no longer granted)");
        legacyBranch.ShouldBeGreaterThan(helperBranch);
        standaloneHeredoc.ShouldBeGreaterThan(legacyBranch, "the standalone helper is installed only for the legacy layout, whose sudoers grants it to an older server");
    }

    [Fact]
    public void HelperPaths_MatchInstallScript_AndLiveInARootOwnedTree()
    {
        // Producer (installer) and consumer (server-rendered snippets) must name the same files.
        InstallScript.ShouldContain($"PACKAGE_INSTALL_HELPER=\"{LinuxPackageInstallHelper.FilePath}\"\n");
        InstallScript.ShouldContain($"UPGRADE_PRIV_HELPER=\"{LinuxUpgradePrivHelper.FilePath}\"\n");

        LinuxPackageInstallHelper.FilePath.ShouldStartWith("/usr/libexec/");
        LinuxUpgradePrivHelper.FilePath.ShouldStartWith("/usr/libexec/", customMessage: "NOT under /opt/squid-tentacle (chown'd to the service user) and NOT /usr/local (group-writable by 'staff' on Debian)");

        // The snapshot dir must not be a path the service user can rename/replace: under the
        // service-owned /var/lib/squid-tentacle it would be steerable by symlink swap.
        LinuxUpgradePrivHelper.RollbackSnapshotDir.ShouldNotStartWith("/var/lib/squid-tentacle/");
    }

    [Fact]
    public void InstallScript_HelpersAreInstalledRootOwned_FromQuotedHeredocs()
    {
        InstallScript.ShouldContain("<<'HELPER_EOF'", customMessage: "heredocs must be QUOTED so the helper bodies are written verbatim");
        InstallScript.ShouldContain("<<'PRIV_EOF'");
        InstallScript.ShouldContain("install -d -o 0 -g 0 -m 0755 \"$(dirname \"$helper_path\")\"");
        InstallScript.ShouldContain("chown 0:0 \"${helper_path}.tmp\"");
        InstallScript.ShouldContain("chmod 0755 \"${helper_path}.tmp\"");
    }

    [Fact]
    public void InstallScript_EmbeddedBodies_AreByteIdenticalToTheSsotResources()
    {
        // The server embeds the SSOT resources so an older host is refreshed by an upgrade; the installer
        // embeds copies. A one-byte drift would mean fresh installs and refreshed hosts run different
        // helpers.
        PrivilegeLayoutFiles.ExtractHeredoc(InstallScript, PrivilegeLayoutFiles.UpgradePrivDelimiter).ShouldBe(PrivilegeLayoutFiles.UpgradePrivResource);
        PrivilegeLayoutFiles.ExtractHeredoc(InstallScript, PrivilegeLayoutFiles.PackageInstallDelimiter).ShouldBe(PrivilegeLayoutFiles.PackageInstallResource);
        PrivilegeLayoutFiles.ExtractHeredoc(InstallScript, PrivilegeLayoutFiles.SudoersDelimiter).ShouldBe(PrivilegeLayoutFiles.SudoersResource);
    }

    [Fact]
    public void ServerEmbeddedResources_AreTheSameBytesAsTheFilesInTheRepo()
    {
        LinuxUpgradePrivHelper.UpgradePrivBody.ShouldBe(PrivilegeLayoutFiles.UpgradePrivResource);
        LinuxUpgradePrivHelper.SudoersBody.ShouldBe(PrivilegeLayoutFiles.SudoersResource);
    }

    [Fact]
    public void RenderedUpgradeScript_EmbedsTheSameBytes_ForTheLegacyHostRefresh()
    {
        var script = LinuxTentacleUpgradeStrategy.BuildScript("1.4.2");

        script.ShouldContain("<<'SQUID_UPGRADE_PRIV_EOF'\n" + PrivilegeLayoutFiles.UpgradePrivResource + "SQUID_UPGRADE_PRIV_EOF\n");
        script.ShouldNotContain("SQUID_PACKAGE_INSTALL_EOF", customMessage: "the refresh must not write a standalone package-install helper: package installation is granted only through the upgrade-priv verb");
        script.ShouldContain("<<'SQUID_SUDOERS_EOF'\n" + PrivilegeLayoutFiles.SudoersResource + "SQUID_SUDOERS_EOF\n");
        Regex.IsMatch(script, @"\{\{[A-Z_]+\}\}").ShouldBeFalse("an unreplaced {{PLACEHOLDER}} would ship literally to every agent");
    }

    [Fact]
    public void UpgradeScriptTemplate_EveryPlaceholderIsSubstituted_AndTheSetIsPinned()
    {
        var template = File.ReadAllText(PrivilegeLayoutFiles.ResourcePath("upgrade-linux-tentacle.sh"));
        var placeholders = Regex.Matches(template, @"\{\{([A-Z0-9_]+)\}\}").Select(m => m.Groups[1].Value).Distinct().OrderBy(x => x, StringComparer.Ordinal).ToArray();

        placeholders.ShouldBe(new[]
        {
            "DOWNLOAD_BASE_URL_OVERRIDE", "DOWNLOAD_URL", "EXPECTED_SHA256", "HEALTHCHECK_RETRIES", "HEALTHCHECK_URL", "INSTALL_DIR", "INSTALL_METHODS",
            "PACKAGE_INSTALL_HELPER", "SERVICE_NAME", "SERVICE_USER", "STATE_DIR", "SUDOERS_BODY", "TARGET_VERSION", "UPGRADE_PRIV_BODY", "UPGRADE_PRIV_HELPER"
        });

        var rendered = LinuxTentacleUpgradeStrategy.BuildScript("1.4.2");

        foreach (var placeholder in placeholders)
            rendered.ShouldNotContain("{{" + placeholder + "}}", customMessage: $"{{{{{placeholder}}}}} is never substituted: it would ship literally to every agent");
    }

    [Fact]
    public void InstallScript_Sudoers_HasNoBackticks_BecauseTheHeredocIsUnquoted()
    {
        // <<SUDOERS_EOF is unquoted so bash expands ${SERVICE_USER}; that mode also runs command
        // substitution on any backtick pair, even inside comments, and injects its output into sudoers.
        PrivilegeLayoutFiles.ExtractHeredoc(InstallScript, PrivilegeLayoutFiles.SudoersDelimiter).ShouldNotContain("`");
        PrivilegeLayoutFiles.SudoersResource.ShouldNotContain("`");
    }

    [Fact]
    public void InstallScript_HelperLayout_DoesNotPreCreateAServiceOwnedRollbackDir_AndRemovesTheStaleOne()
    {
        // A snapshot dir owned by (or under a dir owned by) the service user feeding a root dpkg is a
        // root shell: drop a malicious .deb, get root. Snapshots now live in a root-owned dir the helper
        // creates; a dir left by an older installer is untrusted and removed.
        InstallScript.ShouldContain("rm -rf \"$STATE_DIR/rollback\"");

        var removeIndex = InstallScript.IndexOf("rm -rf \"$STATE_DIR/rollback\"", StringComparison.Ordinal);
        var chownIndex = InstallScript.IndexOf("chown -R \"$SERVICE_USER:$SERVICE_USER\"", StringComparison.Ordinal);

        removeIndex.ShouldBeGreaterThan(-1);
        removeIndex.ShouldBeLessThan(chownIndex, "the stale dir must be gone before anything is chowned to the service user");
        InstallScript.ShouldNotContain($"chown -R \"$SERVICE_USER:$SERVICE_USER\" \"{LinuxUpgradePrivHelper.RollbackSnapshotDir}\"");
    }

    [Fact]
    public void InstallScript_ValidatesWithVisudo_BeforeInstalling_AndProbesTheGrantsAsTheServiceUser()
    {
        InstallScript.ShouldContain("if VISUDO_OUTPUT=$(visudo -c -f \"${SUDOERS_FILE}.tmp\" 2>&1); then");
        InstallScript.ShouldContain("probe_sudo_grant \"$UPGRADE_PRIV_HELPER package-install apt 1.0.0\"");
        InstallScript.ShouldContain("probe_sudo_grant \"$UPGRADE_PRIV_HELPER ping\"");
        InstallScript.ShouldContain("sudo -n -l $1", customMessage: "the probe must be non-interactive: a prompt would hang the installer");
    }

    // ── The assertion ───────────────────────────────────────────────────────

    private static void AssertLeastPrivilege(string sudoers)
    {
        var commands = PrivilegeLayoutFiles.RuleCommands(sudoers);

        commands.ShouldNotBeEmpty();

        foreach (var command in commands)
        {
            command.ShouldNotContain("*", customMessage: $"rule '{command}' has a wildcard: a glob also matches extra arguments (a local .deb, a second path) and sudo-rs rejects the whole file");
            command.ShouldNotContain("=", customMessage: $"rule '{command}' has '=' in its arguments — sudo-rs 0.2.5 rejects it");

            var isHelper = command == LinuxUpgradePrivHelper.FilePath;
            var isFixed = AllowedFixedCommands.Contains(command);

            (isHelper || isFixed).ShouldBeTrue($"rule '{command}' is neither the root-owned upgrade-priv helper (bare path) nor one of the fixed-argument commands {string.Join(" | ", AllowedFixedCommands)}. Any other grant (systemd-run, apt-get, dpkg, dnf, yum, mv, chown, tee, sh, ...) is a generic root escalation for every deployment script.");
        }

        commands.ShouldNotContain(LinuxPackageInstallHelper.FilePath, "package installation is granted only through the upgrade-priv verb");
        commands.ShouldContain(LinuxUpgradePrivHelper.FilePath);
    }

    // ── Helpers ─────────────────────────────────────────────────────────────

    private static IEnumerable<string> VisudoCandidates(VisudoFlavour flavour) => flavour == VisudoFlavour.SudoRs
        ? new[] { "/usr/lib/cargo/bin/visudo", "/usr/sbin/visudo", "/sbin/visudo" }
        : new[] { "/usr/sbin/visudo.ws", "/usr/sbin/visudo", "/sbin/visudo", "/usr/local/sbin/visudo", "/opt/homebrew/sbin/visudo" };

    private static string ResolveVisudo(VisudoFlavour flavour) => VisudoCandidates(flavour).FirstOrDefault(c => File.Exists(c) && IsSudoRs(c) == (flavour == VisudoFlavour.SudoRs));

    /// <summary>Ubuntu 26.04 points <c>/usr/sbin/visudo</c> at sudo-rs through alternatives, so the flavour is decided by the final symlink target.</summary>
    private static bool IsSudoRs(string path)
    {
        var target = File.ResolveLinkTarget(path, returnFinalTarget: true)?.FullName ?? path;

        return target.Contains("/cargo/", StringComparison.Ordinal);
    }

    private static (int ExitCode, string Stdout, string Stderr) RunProcess(string file, string args)
    {
        using var p = new Process
        {
            StartInfo = new ProcessStartInfo(file, args)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            }
        };
        p.Start();
        var stdout = p.StandardOutput.ReadToEnd();
        var stderr = p.StandardError.ReadToEnd();
        p.WaitForExit(TimeSpan.FromSeconds(10));

        return (p.ExitCode, stdout, stderr);
    }
}
