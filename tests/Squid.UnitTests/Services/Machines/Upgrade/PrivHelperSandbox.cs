using System.IO;

namespace Squid.UnitTests.Services.Machines.Upgrade;

/// <summary>
/// Rewrites the production <c>upgrade-priv</c> text so it can run as an ordinary user against temp dirs:
/// only the path constants and the "owned by root" test change; every validator, branch and exec'd argv is
/// the production text. Each rewrite asserts it applied exactly once, so a helper edit that moves one of
/// these lines fails loudly instead of silently testing something else.
/// </summary>
internal static class PrivHelperSandbox
{
    public sealed record Paths(string Stubs, string Snapshots, string Log, string BinDir, string Dropins, string Tmp, string Opt, string Work, string Etc, string ProxyEnv, string Conf);

    /// <param name="setpriv">Whether the (test) host has setpriv: decides the helper's privilege-drop mechanism deterministically, whatever the dev/CI machine has installed.</param>
    public static string Transform(string text, Paths p, bool setpriv = true)
    {
        text = Rewrite(text, "SAFE_PATH=/usr/sbin:/usr/bin:/sbin:/bin\n", $"SAFE_PATH={p.Stubs}:/usr/sbin:/usr/bin:/sbin:/bin:/opt/homebrew/bin\n");
        text = Rewrite(text, "SNAPSHOT_DIR=/var/lib/squid-tentacle-rollback\n", $"SNAPSHOT_DIR={p.Snapshots}\n");
        text = Rewrite(text, "LOG_FILE=/var/log/squid-tentacle-upgrade.log\n", $"LOG_FILE={p.Log}\n");
        text = Rewrite(text, "BIN_LINK=/usr/local/bin/squid-tentacle\n", $"BIN_LINK={Path.Combine(p.BinDir, "squid-tentacle")}\n");
        text = Rewrite(text, "DROPIN_ROOT=/etc/systemd/system\n", $"DROPIN_ROOT={p.Dropins}\n");
        text = Rewrite(text, "TMP_ROOT=/tmp\n", $"TMP_ROOT={p.Tmp}\n");
        text = Rewrite(text, "OPT_ROOT=/opt\n", $"OPT_ROOT={p.Opt}\n");
        text = Rewrite(text, "WORK_ROOT=/var/lib/squid-tentacle-work\n", $"WORK_ROOT={p.Work}\n");
        text = Rewrite(text, "ETC_DIR=/etc/squid-tentacle\n", $"ETC_DIR={p.Etc}\n");
        text = Rewrite(text, "PROXY_ENV_FILE=/etc/environment\n", $"PROXY_ENV_FILE={p.ProxyEnv}\n");
        text = Rewrite(text, "CONF_DIR=/etc/squid-tentacle-upgrade\n", $"CONF_DIR={p.Conf}\n");
        text = Rewrite(text, "ROOT_UID=0\n", "ROOT_UID=$(id -u)\n");

        // The test user is not root: "owned by root" means "owned by me" here, and install cannot chown to root.
        text = Rewrite(text, "owned_by_root() { [ \"$(owner_uid \"$1\")\" = 0 ]; }", "owned_by_root() { [ \"$(owner_uid \"$1\")\" = \"$(id -u)\" ]; }");
        text = Rewrite(text, "have_setpriv() { command -v setpriv >/dev/null 2>&1; }", setpriv ? "have_setpriv() { return 0; }" : "have_setpriv() { return 1; }");
        text = Rewrite(text, "install -d -o 0 -g 0 -m 0755", "install -d -m 0755");
        text = Rewrite(text, "install -d -o 0 -g 0 -m 0700", "install -d -m 0700");

        return text;
    }

    private static string Rewrite(string text, string old, string replacement)
    {
        (text.Split(old).Length - 1).ShouldBe(1, $"the helper text no longer contains exactly one '{old.Trim()}': update the test transform together with the helper");

        return text.Replace(old, replacement, StringComparison.Ordinal);
    }
}
