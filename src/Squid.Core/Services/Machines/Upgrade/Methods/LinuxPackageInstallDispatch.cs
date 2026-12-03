namespace Squid.Core.Services.Machines.Upgrade.Methods;

/// <summary>
/// The bash fragment shared by <see cref="AptUpgradeMethod"/> and <see cref="YumUpgradeMethod"/> that decides HOW this host lets the
/// service user install the package. The decision asks sudo (never the existence of a helper file: a helper that is on disk but not
/// granted, e.g. left behind after a failed layout refresh, must not be called).
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item><c>priv</c> - the upgrade-priv helper answers <c>ping</c> with version 2 or later: package installation goes through its
/// <c>package-install</c> verb. This is the only way the helper layout grants it, so an older Squid server (which only knows the
/// standalone helper) fails before it changes anything on the host.</item>
/// <item><c>helper</c> - the standalone package-install helper of 1.9.9+ installers is granted (<c>sudo -n -l</c> says so).</item>
/// <item>empty - installs older than 1.9.9: the legacy argument-wildcard rules, exact commands unchanged.</item>
/// </list>
/// Both variables are also read by the apt snapshot step: <c>PRIV_PING</c> non-empty means the helper is granted at all.
/// </remarks>
internal static class LinuxPackageInstallDispatch
{
    public static string RenderSelect()
    {
        return $$"""
                 # How is package installation granted on this host? Ask sudo itself.
                 PRIV_PING=""
                 PKG_INSTALL_VIA=""
                 if [ -x "{{LinuxUpgradePrivHelper.FilePath}}" ]; then
                   PRIV_PING=$(sudo -n "{{LinuxUpgradePrivHelper.FilePath}}" ping 2>/dev/null || true)
                 fi
                 case "$PRIV_PING" in
                   squid-tentacle-upgrade-priv/[2-9]*) PKG_INSTALL_VIA=priv ;;
                   *)
                     if [ -x "{{LinuxPackageInstallHelper.FilePath}}" ] && sudo -n -l "{{LinuxPackageInstallHelper.FilePath}}" >/dev/null 2>&1; then
                       PKG_INSTALL_VIA=helper
                     fi
                     ;;
                 esac
                 """;
    }
}
