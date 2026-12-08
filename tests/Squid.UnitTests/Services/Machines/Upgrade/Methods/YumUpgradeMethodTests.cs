using System.IO;
using Squid.Core.Services.Machines.Upgrade.Methods;

namespace Squid.UnitTests.Services.Machines.Upgrade.Methods;

public sealed class YumUpgradeMethodTests
{
    private static readonly YumUpgradeMethod Method = new();

    [Fact]
    public void PackagingRelease_PinnedToWorkflowContract()
    {
        // The RPM packaging release iteration is owned by TWO places:
        //   1. publish-linux-packages.yml's `--package "squid-tentacle-${V}-1.${arch}.rpm"`
        //   2. YumUpgradeMethod.PackagingRelease (this constant)
        //
        // If they drift, every yum upgrade silently falls through to
        // tarball — because `dnf install squid-tentacle-1.4.0-1` won't
        // find anything when the repo actually has `-2`. No error, just
        // slow + user confusion.
        //
        // This test reads the workflow YAML and regex-extracts the literal,
        // then compares. Breaking either side forces this test to fail and
        // makes the coupling explicit at PR-review time.
        var workflowPath = Path.Combine(FindRepoRoot(), ".github/workflows/publish-linux-packages.yml");
        var workflow = File.ReadAllText(workflowPath);

        // Pattern matches: --package "squid-tentacle-${{ ... }}-1.${{ ... }}.rpm"
        var m = System.Text.RegularExpressions.Regex.Match(
            workflow,
            @"--package\s+""squid-tentacle-\$\{\{[^}]+\}\}-(?<rel>\d+)\.\$\{\{");

        m.Success.ShouldBeTrue(
            "could not find the RPM --package argument in publish-linux-packages.yml — workflow structure changed?");

        var workflowRelease = m.Groups["rel"].Value;

        workflowRelease.ShouldBe(YumUpgradeMethod.PackagingRelease,
            $"publish-linux-packages.yml produces squid-tentacle-X.Y.Z-{workflowRelease}.rpm " +
            $"but YumUpgradeMethod.PackagingRelease says {YumUpgradeMethod.PackagingRelease}. " +
            "These two must stay in sync — every yum upgrade pins the release number and fails silently (falls through to tarball) on mismatch.");
    }

    private static string FindRepoRoot()
    {
        // Walk up from the test binary's dir until we find .git — stable even
        // when tests are executed via `dotnet test` from any cwd.
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !Directory.Exists(Path.Combine(dir.FullName, ".git")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("Could not locate .git directory — test must run inside the Squid repo working tree");
    }

    [Fact]
    public void Name_IsLowercaseStableIdentifier()
    {
        Method.Name.ShouldBe("yum");
    }

    [Fact]
    public void RequiresExplicitSwap_IsFalse_BecauseRpmWritesFilesDirectly()
    {
        Method.RequiresExplicitSwap.ShouldBeFalse();
    }

    [Fact]
    public void Render_PrefersDnf_FallsBackToYum()
    {
        // Modern RHEL 8+ / Fedora / Rocky default to dnf; older RHEL 7 still
        // has yum. dnf is a drop-in replacement so both invocations work,
        // but dnf gets first-pick (faster transactions, better errors).
        var snippet = Method.RenderDetectAndInstall("1.4.0");

        var dnfIdx = snippet.IndexOf("YUM_BIN=dnf", StringComparison.Ordinal);
        var yumIdx = snippet.IndexOf("YUM_BIN=yum", StringComparison.Ordinal);

        dnfIdx.ShouldBeGreaterThan(-1, "dnf branch must be present");
        yumIdx.ShouldBeGreaterThan(-1, "yum fallback must be present");
        dnfIdx.ShouldBeLessThan(yumIdx, "dnf must be probed before yum (preferred on modern distros)");
    }

    [Fact]
    public void Render_ProbesYumRepoFile_Not_JustBinary()
    {
        // The squid-tentacle.repo file presence guarantees the package will
        // resolve to OUR repo, not a colliding name from EPEL or similar.
        var snippet = Method.RenderDetectAndInstall("1.4.0");

        snippet.ShouldContain("/etc/yum.repos.d/squid-tentacle.repo");
    }

    [Fact]
    public void Render_PinsExactNVR_NameVersionRelease()
    {
        // RPM's NVR format. The "-1" packaging release is hardcoded to
        // match publish-linux-packages.yml's `--package "squid-tentacle-${V}-1.${arch}.rpm"`.
        var snippet = Method.RenderDetectAndInstall("1.4.0");

        snippet.ShouldContain("squid-tentacle-1.4.0-1");
    }

    [Fact]
    public void Render_GatesOnInstallOk()
    {
        Method.RenderDetectAndInstall("1.4.0").TrimStart()
            .ShouldStartWith("if [ \"$INSTALL_OK\" != \"1\" ]");
    }

    [Fact]
    public void Render_SetsInstallMethodToYum_OnSuccess()
    {
        var snippet = Method.RenderDetectAndInstall("1.4.0");

        snippet.ShouldContain("INSTALL_METHOD=yum");
    }

    [Fact]
    public void Render_RecordsOldVersionForManualRollback()
    {
        Method.RenderDetectAndInstall("1.4.0").ShouldContain("OLD_VERSION_RPM=$(rpm -q squid-tentacle");
    }

    [Fact]
    public void Render_ChoosesTheInstallPath_ByAskingSudo_NeverByTheExistenceOfAHelperFile()
    {
        var snippet = Method.RenderDetectAndInstall("1.4.0");

        snippet.ShouldContain($"sudo -n \"{LinuxUpgradePrivHelper.FilePath}\" ping", customMessage: "the upgrade-priv grant is asked of sudo itself");
        snippet.ShouldContain($"sudo -n -l \"{LinuxPackageInstallHelper.FilePath}\"", customMessage: "the standalone helper grant is asked of sudo itself, so pre-1.9.9 installs keep the legacy command");
        snippet.ShouldNotContain($"if [ -x \"{LinuxPackageInstallHelper.FilePath}\" ]; then", customMessage: "file existence alone must not choose the helper");
        snippet.ShouldContain($"sudo -n \"{LinuxUpgradePrivHelper.FilePath}\" package-install \"$YUM_BIN\" \"1.4.0-{YumUpgradeMethod.PackagingRelease}\"",
            customMessage: "the verb gets the full VERSION-RELEASE so PackagingRelease stays the server's single source of truth");
        snippet.ShouldContain($"sudo -n \"{LinuxPackageInstallHelper.FilePath}\" \"$YUM_BIN\" \"1.4.0-{YumUpgradeMethod.PackagingRelease}\"",
            customMessage: "the standalone helper gets the full VERSION-RELEASE too");
    }

    [Fact]
    public void Render_LegacyBranch_KeepsPre199CommandVerbatim()
    {
        // Pre-1.9.9 sudoers: '/usr/bin/dnf install -y squid-tentacle-*'.
        Method.RenderDetectAndInstall("1.4.0").ShouldContain("if sudo $YUM_BIN install -y \"squid-tentacle-1.4.0-1\"; then");
    }
}
