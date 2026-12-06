namespace Squid.Message.Models.Setup;

/// <summary>
/// Capabilities the running API host advertises on its anonymous <c>GET /api/setup/status</c>, so a client that
/// has no credentials yet (an installer) can decide what to configure for this server.
/// </summary>
public static class ServerCapabilities
{
    /// <summary>
    /// The server's Linux Tentacle upgrade script drives the root-owned <c>upgrade-priv</c> helper (and refreshes
    /// older hosts onto that layout). <c>install-tentacle.sh</c> writes the helper-only sudoers layout only for a
    /// server advertising this; its copy of the string is pinned by <c>InstallTentacleSudoersTests</c>. A server
    /// that predates it does not report the field, which installers treat as "legacy layout".
    /// </summary>
    public const string PrivilegeHelperUpgrade = "privilege-helper-upgrade";

    public static IReadOnlyList<string> Advertised { get; } = new[] { PrivilegeHelperUpgrade };
}
