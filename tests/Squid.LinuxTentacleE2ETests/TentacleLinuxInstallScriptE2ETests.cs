using Squid.LinuxTentacleE2ETests.Infrastructure;

namespace Squid.LinuxTentacleE2ETests;

/// <summary>
/// Phase 12.M.L.A.1 — first E2E coverage of the production
/// <c>deploy/scripts/install-tentacle.sh</c> bootstrap installer.
///
/// <para>This is the smallest viable scope for Section A: <b>bogus
/// version → exit 1</b>. No successful install means no symlinks, no
/// service install, no sudoers — minimal pollution surface, minimal
/// cleanup, but real coverage of the .sh's argument parsing + URL
/// construction + curl error handling code paths.</para>
///
/// <para>Subsequent phases (12.M.L.A.2+) will exercise the full install
/// happy path with comprehensive cleanup of <c>/etc/squid-tentacle</c>,
/// <c>/var/lib/squid-tentacle</c>, <c>/usr/local/bin/squid-tentacle</c>,
/// systemd unit, sudoers rule, etc. The fixture's <see cref="LinuxInstallScriptContext.Dispose"/>
/// already cleans all of those paths defensively, so this test class's
/// scope expansion is just additive.</para>
///
/// <para>Tier: 🟢 H (Rule 12.4) — drives the real production .sh against
/// real bash + real curl + real <see cref="Infrastructure.LocalReleaseMirror"/>
/// returning real HTTP 404. No mocks at OS-resource layer.</para>
/// </summary>
[Trait("Category", LinuxTentacleE2ECategories.InstallScript)]
[Collection(LinuxTentacleHostStateCollection.Name)]
public sealed class TentacleLinuxInstallScriptE2ETests
{
    [Fact]
    [Trait("Category", LinuxTentacleE2ECategories.CalamariLookup)]
    public void CalamariTemplate_NativeInstall_UsesBundledSiblingWithoutCalamariOnPath()
    {
        if (!LinuxInstallScriptContext.IsAvailable) return;

        using var ctx = new LinuxInstallScriptContext();
        var executionDir = Path.Combine(Path.GetTempPath(), $"squid-calamari-template-{Guid.NewGuid():N}");

        try
        {
            const string version = "1.6.0-calamari-path";
            const string calamariShim = """
                #!/usr/bin/env bash
                set -euo pipefail
                printf 'ProcessPath:%s\nArgs:%s\n' "$0" "$*" > "$SQUID_CALAMARI_E2E_MARKER"
                """;
            ctx.Mirror.StagePreBuiltArchive(ctx.BuildInstallTarGz(version, calamariShim));

            var (installExit, installOutput) = ctx.RunInstallScript(version);
            installExit.ShouldBe(0,
                customMessage: $"native install MUST succeed before rendering the Calamari template. output:\n{installOutput}");

            var bundledCalamari = Path.Combine(ctx.InstallDir, "versions", version, "squid-calamari");
            File.Exists(bundledCalamari).ShouldBeTrue(
                customMessage: "the installed version directory must contain the bundled Calamari binary");
            File.GetUnixFileMode(bundledCalamari).HasFlag(UnixFileMode.UserExecute).ShouldBeTrue(
                customMessage: "install-tentacle.sh must mark the bundled squid-calamari executable");

            Directory.CreateDirectory(executionDir);
            var toolsDirectory = Path.Combine(executionDir, "tools");
            Directory.CreateDirectory(toolsDirectory);
            var kubectlPath = Path.Combine(toolsDirectory, "kubectl");
            File.WriteAllText(kubectlPath, "#!/usr/bin/env bash\nexit 0\n");
            File.SetUnixFileMode(kubectlPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            File.CreateSymbolicLink(
                Path.Combine(toolsDirectory, "squid-tentacle"),
                Path.Combine(ctx.InstallDir, "squid-tentacle"));

            var markerPath = Path.Combine(executionDir, "calamari-marker.txt");
            var packagePath = Path.Combine(executionDir, "package.yaml");
            var variablesPath = Path.Combine(executionDir, "variables.json");
            var sensitiveVariablesPath = Path.Combine(executionDir, "sensitive-variables.json");
            var scriptPath = Path.Combine(executionDir, "resolve-calamari.sh");
            File.WriteAllText(packagePath, "apiVersion: v1\n");
            File.WriteAllText(variablesPath, "{}");
            File.WriteAllText(sensitiveVariablesPath, "{}");

            var payload = new Squid.Core.Services.DeploymentExecution.Infrastructure.CalamariPayload
            {
                TemplateBody = Squid.Core.Services.Common.UtilService.GetEmbeddedScriptContent("DeployByCalamari.sh"),
                SensitivePassword = "test-sensitive-password"
            };
            var renderedTemplate = payload.FillTemplate(packagePath, variablesPath, sensitiveVariablesPath);
            renderedTemplate.ShouldNotContain("{{", customMessage: "rendered production template must not retain placeholders");
            File.WriteAllText(scriptPath, renderedTemplate);

            var psi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = "/bin/bash",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            psi.Environment["PATH"] = $"{toolsDirectory}:/usr/bin:/bin";
            psi.Environment["SQUID_CALAMARI_E2E_MARKER"] = markerPath;
            psi.ArgumentList.Add(scriptPath);

            using var process = System.Diagnostics.Process.Start(psi)
                ?? throw new InvalidOperationException("Failed to launch the rendered Calamari template");
            var stdout = process.StandardOutput.ReadToEnd();
            var stderr = process.StandardError.ReadToEnd();
            process.WaitForExit(30_000).ShouldBeTrue("the rendered Calamari template must complete within 30 seconds");
            process.ExitCode.ShouldBe(0,
                customMessage: $"the Linux template must resolve bundled Calamari without PATH. stdout:\n{stdout}\nstderr:\n{stderr}");

            File.Exists(markerPath).ShouldBeTrue(
                customMessage: $"the bundled Calamari shim must have been invoked. stdout:\n{stdout}\nstderr:\n{stderr}");
            var marker = File.ReadAllText(markerPath);
            marker.ShouldContain(Path.GetFullPath(bundledCalamari),
                customMessage: $"the template must execute Calamari beside the resolved Tentacle. marker:\n{marker}");
            marker.ShouldContain("apply-yaml", customMessage: $"the rendered arguments must reach Calamari. marker:\n{marker}");
            marker.ShouldContain($"--file={packagePath}", customMessage: $"the package path must be rendered. marker:\n{marker}");

            ctx.MarkClean();
        }
        finally
        {
            try { if (Directory.Exists(executionDir)) Directory.Delete(executionDir, recursive: true); }
            catch { /* best-effort */ }
        }
    }

    // ========================================================================
    // A2.u1-Linux — Bogus version → exit 1, clean error message, no partial install
    //
    // Production scenario this pins: operator typos `--version 1.0.0` as
    // `--version 1.O.O` (letter O instead of zero) OR specifies a version
    // that doesn't exist (typo'd commit-derived version). The .sh's
    // tarball download fails for both URL forms (plain + v-prefixed) →
    // exits 1 with operator-actionable error.
    //
    // Why this test catches a real regression class:
    //   - .sh's --version arg parsing fails to set VERSION → falls back
    //     to "latest" → APT install path attempts (different code path
    //     entirely) → silent success on the wrong version
    //   - .sh's URL construction loses --version value → downloads
    //     "latest" tarball regardless of operator's intent
    //   - .sh's curl error handling regression → swallows 404 + reports
    //     success → operator believes wrong version installed
    //   - .sh's exit-on-failure regression → continues past failed
    //     download → tries `tar xzf` on empty file → cryptic error
    //
    // Test mechanism: configure the LocalReleaseMirror to 404 BOTH the
    // plain-version AND the v-prefixed download URLs (.sh tries both per
    // line 234-241). No tarball is staged → both URL forms 404. .sh's
    // download_ok wrapper retries 3× per URL; both URLs fail → exit 1
    // with "Could not download" error.
    //
    // Reverse-asserts: INSTALL_DIR was never created (.sh's mkdir -p
    // happens AFTER successful curl download); /etc/* paths were never
    // touched; no service installed.
    // ========================================================================

    [Fact]
    public void A2u1_BogusVersion_ExitsOneWithCleanErrorAndNoPartialInstall()
    {
        if (!LinuxInstallScriptContext.IsAvailable) return;

        using var ctx = new LinuxInstallScriptContext();

        // Configure mirror to 404 every download URL for this version.
        // The .sh tries plain + v-prefixed, so both must 404.
        const string bogusVersion = "999.999.999-bogus-test";
        ctx.Mirror.ConfigureNotFoundForVersion(bogusVersion);
        ctx.Mirror.ConfigureNotFoundForVersion($"v{bogusVersion}");

        var (exitCode, output) = ctx.RunInstallScript(bogusVersion);

        // Exit 1 — install-tentacle.sh's documented "could not download"
        // failure code (line 240).
        exitCode.ShouldBe(1,
            customMessage: $"bogus --version MUST cause install-tentacle.sh to exit 1 after both download attempts (plain + v-prefixed) 404. " +
                          $"Got exit {exitCode}. " +
                          $"If 0: download somehow succeeded — mirror staged a tarball it shouldn't have, OR .sh's exit-on-failure regressed. " +
                          $"If non-1: a different .sh failure path fired BEFORE the curl loop (arch detect? root check?) — investigate. " +
                          $"output tail (last 2k chars):\n{(output.Length > 2000 ? "..." + output.Substring(output.Length - 2000) : output)}");

        // Operator-actionable error MUST surface in stdout. Without this,
        // exit 1 + no message = operator has no idea what to fix.
        output.ShouldContain("Could not download",
            customMessage: $"stdout MUST contain operator-actionable 'Could not download' diagnostic. " +
                          $"output tail:\n{(output.Length > 2000 ? "..." + output.Substring(output.Length - 2000) : output)}");

        // The error MUST echo BOTH attempted URLs (plain + v-prefixed).
        // Operators see them in logs to verify the mirror config and DNS
        // resolution (4xx vs DNS-fail are distinct fixes).
        output.ShouldContain($"{bogusVersion}/squid-tentacle-{bogusVersion}-",
            customMessage: $"stdout MUST echo the constructed download URL containing the version. Operators use this to verify their --version typo. " +
                          $"output tail:\n{(output.Length > 2000 ? "..." + output.Substring(output.Length - 2000) : output)}");

        // Reverse-assert: INSTALL_DIR was never created. The .sh's
        // `mkdir -p "$INSTALL_DIR"` (line 251) only runs AFTER successful
        // curl download. If it exists, .sh's exit-on-failure regressed
        // and post-download steps ran on an empty/missing tarball.
        Directory.Exists(ctx.InstallDir).ShouldBeFalse(
            customMessage: $"INSTALL_DIR at {ctx.InstallDir} MUST NOT exist after a failed-download install. " +
                          $".sh's `mkdir -p` runs only after successful curl; if dir exists, the .sh proceeded past the download failure (regression).");

        // Reverse-assert: no system-wide artefacts. Belt-and-braces: the
        // .sh's post-extract block writes /etc/squid-tentacle/ etc. only
        // after a successful tarball download. If any of these got
        // written despite exit 1, the .sh's exit ordering regressed.
        Directory.Exists("/etc/squid-tentacle").ShouldBeFalse(
            customMessage: "/etc/squid-tentacle MUST NOT exist after a failed install. If present: .sh proceeded past the download failure into post-install steps (regression in exit ordering).");

        Directory.Exists("/var/lib/squid-tentacle").ShouldBeFalse(
            customMessage: "/var/lib/squid-tentacle MUST NOT exist after a failed install (created by the .sh's post-install block, which never ran).");

        File.Exists("/usr/local/bin/squid-tentacle").ShouldBeFalse(
            customMessage: "/usr/local/bin/squid-tentacle symlink MUST NOT exist after a failed install — symlink creation is post-extract.");

        ctx.MarkClean();
    }

    // ========================================================================
    // A1.h-Linux — Happy path: --version X.Y.Z installs binary + symlink chain
    //               + post-install dirs, exits 0
    //
    // Production scenario this pins: operator runs the documented one-liner
    //   curl -fsSL .../install-tentacle.sh | sudo bash -s -- --version 1.6.0
    // → binary lands at INSTALL_DIR, symlink chain on PATH, post-install
    // dirs (config, state, workspace) created, "Verified: squid-tentacle
    // executable" printed.
    //
    // Why this test is critical: it's THE prerequisite for every
    // downstream operation. If install regresses, no upgrade can run,
    // no register can persist, no deploy can dispatch. Currently zero
    // Linux E2E coverage on this path.
    //
    // Test mechanism:
    //   1. Build a tarball with a placeholder Squid.Tentacle binary
    //      (the test service script, which handles `version` + `help`
    //      subcommands and would block on systemd start otherwise).
    //   2. Stage on LocalReleaseMirror.
    //   3. Run install-tentacle.sh via sudo bash with --version (matches
    //      operator one-liner shape).
    //   4. Assert exit 0 + binary file exists + symlink chain wired up
    //      + post-install dirs (created).
    //
    // Why placeholder binary handles `help`: install-tentacle.sh's line
    // 510-516 verification step runs `squid-tentacle help`. Without a
    // `help` fast-path, the placeholder's main loop is sleep-forever,
    // and the install .sh would hang. Real Squid.Tentacle's CLI handles
    // help similarly — the J.M.L.A.2 first-runner caught this gap.
    //
    // Recommended overrides (set by fixture):
    //   - INSTALL_DIR=test-private  (avoids /opt collision)
    //   - DOWNLOAD_BASE=mirror      (offline + deterministic tarball)
    //   - NO_PKG_INSTALL=1          (skip APT/RPM probe — test is offline)
    //   - CREATE_USER=no            (skip useradd; sudoers block also skipped)
    //   - SQUID_BASE_URL=http://localhost:1  (defensive)
    //
    // Tier: 🟢 H (Rule 12.4) — drives the real production .sh against
    // real bash + real curl + real LocalReleaseMirror serving real
    // tar.gz + real sudo orchestration of mkdir + chmod + symlinks.
    //
    // Expected runtime: ~10-15s (curl LAN download + extract + chmod +
    // symlinks + dir creation + verify-help on placeholder).
    // ========================================================================

    [Fact]
    public void A1h_HappyPath_InstallsBinaryAndCreatesSymlinkChain()
    {
        if (!LinuxInstallScriptContext.IsAvailable) return;

        using var ctx = new LinuxInstallScriptContext();

        // Stage a tarball with the placeholder Squid.Tentacle binary.
        // The .sh tries plain version URL first (line 230); we serve
        // the same bytes for any URL via StagePreBuiltArchive.
        const string version = "1.6.0-installtest";
        var tarball = ctx.BuildInstallTarGz(version);
        ctx.Mirror.StagePreBuiltArchive(tarball);

        var (exitCode, output) = ctx.RunInstallScript(version);

        exitCode.ShouldBe(0,
            customMessage: $"happy-path install MUST exit 0. Got {exitCode}. " +
                          $"If 1: download/extract/symlink failed (likely curl URL mismatch with mirror, OR `tar xzf` rejected our tarball format, OR sudoer chain broke). " +
                          $"If 2: `Unknown option:` from arg parsing. " +
                          $"output tail (last 2k chars):\n{(output.Length > 2000 ? "..." + output.Substring(output.Length - 2000) : output)}");

        // The mirror serves the real sha256 of the staged tarball, so the installer's checksum verification ran and matched.
        output.ShouldContain("SHA256 verified",
            customMessage: $"the happy path installs a tarball whose published .sha256 matches; the installer must say so. output tail:\n{(output.Length > 2000 ? "..." + output.Substring(output.Length - 2000) : output)}");

        // Operator-visible "Installation Complete" banner — pins the
        // .sh's success message contract.
        output.ShouldContain("Installation Complete",
            customMessage: $"stdout MUST contain 'Installation Complete' banner. Operators tail this for confirmation. output tail:\n{(output.Length > 2000 ? "..." + output.Substring(output.Length - 2000) : output)}");

        // Verification step ran AND succeeded — the .sh prints
        // "Verified: squid-tentacle executable" only when `${BINARY_NAME}
        // help` exits 0. If absent: either help fast-path missing OR
        // PATH wiring broke.
        output.ShouldContain("Verified: squid-tentacle executable",
            customMessage: $"stdout MUST contain 'Verified: squid-tentacle executable' — the .sh's post-install verification (line 510-516) ran the binary's `help` subcommand successfully. " +
                          $"If absent: placeholder binary doesn't handle `help` (fall-through to sleep loop, .sh hangs OR exits non-zero on its own timeout) " +
                          $"OR symlink chain didn't put `squid-tentacle` on PATH. " +
                          $"output tail:\n{(output.Length > 2000 ? "..." + output.Substring(output.Length - 2000) : output)}");

        // Versioned layout: the binary lives under versions/<v>, selected by a stable
        // `current` symlink. The fixture adds version.txt so the placeholder reports
        // the requested version and exercises the production versioned-layout branch.
        var versionsDir = Path.Combine(ctx.InstallDir, "versions");
        Directory.Exists(versionsDir).ShouldBeTrue(
            customMessage: $"versioned install MUST create {versionsDir}. If absent: the .sh fell back to flat layout (binary couldn't report a version) OR the versioned extract regressed.");

        var currentPointer = Path.Combine(ctx.InstallDir, "current");
        new DirectoryInfo(currentPointer).LinkTarget.ShouldNotBeNull(
            $"{currentPointer} MUST be a symlink (the version pointer). If null: `current` is a real dir, not the atomic pointer — the `ln -sfn` / `mv -T` swap regressed.");

        File.Exists(Path.Combine(currentPointer, "Squid.Tentacle")).ShouldBeTrue(
            customMessage: $"binary MUST be reachable at {currentPointer}/Squid.Tentacle (through the `current` pointer). " +
                          "If absent: `current` points at the wrong dir OR the staged tree wasn't moved into versions/<v>.");

        // Symlink within INSTALL_DIR — `ln -sf $INSTALL_DIR/Squid.Tentacle $INSTALL_DIR/squid-tentacle`.
        var binaryNameSymlink = Path.Combine(ctx.InstallDir, "squid-tentacle");
        File.Exists(binaryNameSymlink).ShouldBeTrue(
            customMessage: $"well-known-name symlink MUST exist at {binaryNameSymlink}. " +
                          ".sh's `ln -sf $INSTALL_DIR/Squid.Tentacle $INSTALL_DIR/squid-tentacle` (line 264) ran but produced no symlink — defensive ln failed silently?");

        // Symlink on PATH (/usr/local/bin/) — `ln -sf $INSTALL_DIR/squid-tentacle /usr/local/bin/squid-tentacle`.
        File.Exists("/usr/local/bin/squid-tentacle").ShouldBeTrue(
            customMessage: "/usr/local/bin/squid-tentacle symlink MUST exist after install — operators register + run via this PATH-resolved name. " +
                          "If absent: .sh skipped the symlink (perhaps /usr/local/bin doesn't exist, but it's standard on every distro), OR sudo couldn't write there.");

        // Post-install dirs created (the .sh creates these unconditionally).
        Directory.Exists("/etc/squid-tentacle").ShouldBeTrue(
            customMessage: "/etc/squid-tentacle MUST exist after install (CONFIG_DIR — register + run persist instance state here). " +
                          "If absent: .sh's `mkdir -p $CONFIG_DIR` (line 296-299) didn't run — likely `[ ! -d $CONFIG_DIR ]` returned false (so dir already existed pre-test, but cleanup matrix should have removed it).");

        Directory.Exists("/var/lib/squid-tentacle").ShouldBeTrue(
            customMessage: "/var/lib/squid-tentacle MUST exist after install (STATE_DIR — upgrade flow's last-upgrade.json + lock + events go here).");

        ctx.MarkClean();
    }

    // ========================================================================
    // Tarball checksum policy (same as the in-UI tarball upgrade / root helper):
    // a published valid .sha256 MUST match; a missing one warns and proceeds.
    // Tier: 🟢 H — real install-tentacle.sh, real bash/curl/sha256sum/tar, real mirror.
    // ========================================================================

    [Fact]
    public void A1h_PublishedChecksumMismatch_ExitsSevenAndInstallsNothing()
    {
        if (!LinuxInstallScriptContext.IsAvailable) return;

        using var ctx = new LinuxInstallScriptContext();

        const string version = "1.6.0-badsum";
        ctx.Mirror.StagePreBuiltArchive(ctx.BuildInstallTarGz(version));
        ctx.Mirror.StageSha256Override(new string('a', 64) + "  squid-tentacle.tar.gz");

        var (exitCode, output) = ctx.RunInstallScript(version);

        exitCode.ShouldBe(7, customMessage: $"a published checksum that does not match MUST abort with exit 7. output tail:\n{(output.Length > 2000 ? "..." + output.Substring(output.Length - 2000) : output)}");
        output.ShouldContain("SHA256 mismatch");
        output.ShouldNotContain("Installation Complete");

        Directory.Exists(ctx.InstallDir).ShouldBeFalse(
            customMessage: $"{ctx.InstallDir} MUST NOT exist: a tarball that fails verification must never be extracted or installed.");

        ctx.MarkClean();
    }

    [Fact]
    public void A1h_NoPublishedChecksum_WarnsAndStillInstalls()
    {
        if (!LinuxInstallScriptContext.IsAvailable) return;

        using var ctx = new LinuxInstallScriptContext();

        const string version = "1.6.0-nosum";
        ctx.Mirror.StagePreBuiltArchive(ctx.BuildInstallTarGz(version));
        ctx.Mirror.SuppressSha256Companion();

        var (exitCode, output) = ctx.RunInstallScript(version);

        exitCode.ShouldBe(0, customMessage: $"a release that publishes no checksum must keep installing exactly as before. output tail:\n{(output.Length > 2000 ? "..." + output.Substring(output.Length - 2000) : output)}");
        output.ShouldContain("accepting the download unverified");
        output.ShouldContain("Installation Complete");
        File.Exists(Path.Combine(ctx.InstallDir, "current", "Squid.Tentacle")).ShouldBeTrue();

        ctx.MarkClean();
    }

    // ========================================================================
    // A2.u2-Linux — Plain --version 1.6.0 URL 404s, .sh falls back to v1.6.0
    //               and installs successfully
    //
    // Production scenario this pins: install-tentacle.sh tries TWO download
    // URL forms in sequence (line 230-241):
    //
    //   URL_PLAIN     = ${DOWNLOAD_BASE}/download/${VERSION}/squid-tentacle-${VERSION}-${RID}.tar.gz
    //   URL_V_PREFIXED = ${DOWNLOAD_BASE}/download/v${VERSION}/squid-tentacle-${VERSION}-${RID}.tar.gz
    //
    // Real-world driver: GitHub Releases tag conventions vary across
    // projects. Squid's current pipeline publishes both `v1.6.0` and
    // `1.6.0` tags, but operators on legacy / private mirrors might
    // only have ONE form. The .sh's retry-with-v-prefix is the
    // operator-friendly compatibility shim.
    //
    // Without this test, a regression in the retry logic ships silently:
    //   - .sh stops retrying on 404 → operator on legacy mirror sees
    //     install fail with "could not download 1.6.0" even though
    //     v1.6.0 IS published
    //   - .sh doesn't echo the retry attempt → operators have no log
    //     signal that the fallback was tried (vs "single shot fail")
    //   - .sh's exit-on-failure regression after retry → silently
    //     swallows the v-prefix 404 and exits 0 with no install
    //
    // Test mechanism: configure mirror to 404 ONLY the plain-version
    // URL path (via the new ConfigureNotFoundForPath surgical-404 API
    // — substring match with leading slash boundary). Mirror serves the
    // v-prefixed path normally via StagePreBuiltArchive. Run install,
    // assert exit 0 + retry log message + binary installed.
    //
    // Why surgical-404: ConfigureNotFoundForVersion("1.6.0") would also
    // 404 the v-prefixed URL (substring "1.6.0" appears in both paths).
    // ConfigureNotFoundForPath("/download/1.6.0/") matches ONLY the plain
    // form because the v-prefixed path contains "/download/v1.6.0/".
    //
    // Tier: 🟢 H. Reuses J.M.L.A.2's fixture + tarball builder; only
    // adds the surgical mirror config + retry-message assertion.
    //
    // Expected runtime: ~3-5s (curl 404 fast on plain URL → retry attempt
    // → tarball download succeeds via v-prefix path → standard install).
    // ========================================================================

    [Fact]
    public void A2u2_PlainVersion404FallsBackToVPrefix_InstallSucceeds()
    {
        if (!LinuxInstallScriptContext.IsAvailable) return;

        using var ctx = new LinuxInstallScriptContext();

        const string version = "1.6.0-vfallback";

        // Surgical 404: plain version URL only. v-prefixed URL still serves.
        // The leading slash in "/download/<version>/" disambiguates from
        // the v-prefixed sibling "/download/v<version>/" — ConfigureNotFoundForPath
        // does substring match, and `/download/v1.6.0-vfallback/` does NOT
        // contain `/download/1.6.0-vfallback/` (the leading char of the
        // version segment differs).
        ctx.Mirror.ConfigureNotFoundForPath($"/download/{version}/");

        // Stage tarball. Served by mirror at any URL that doesn't match
        // the surgical-404 path → v-prefixed URL serves successfully.
        var tarball = ctx.BuildInstallTarGz(version);
        ctx.Mirror.StagePreBuiltArchive(tarball);

        var (exitCode, output) = ctx.RunInstallScript(version);

        exitCode.ShouldBe(0,
            customMessage: $"v-prefix fallback install MUST succeed (plain URL 404, v-prefix serves). Got exit {exitCode}. " +
                          $"If 1: .sh's retry logic regressed — operator log should show 'retrying with v...' and install should still succeed. " +
                          $"If 2: arg parsing rejected --version. " +
                          $"output tail (last 2k chars):\n{(output.Length > 2000 ? "..." + output.Substring(output.Length - 2000) : output)}");

        // Operator-visible signal: the .sh MUST log the retry attempt.
        // Without this, operators on legacy mirrors can't distinguish
        // "first attempt succeeded" from "fallback succeeded" — important
        // because if BOTH attempts failed they'd want to know which URL
        // forms were tried.
        output.ShouldContain($"retrying with 'v{version}'",
            customMessage: $"stdout MUST contain 'retrying with v{version}' so operators see the .sh tried both URL forms. " +
                          $"If absent: retry log line at .sh line 236 was dropped — operators tailing the log can't tell whether the fallback fired. " +
                          $"output tail:\n{(output.Length > 2000 ? "..." + output.Substring(output.Length - 2000) : output)}");

        // Operator-visible: the v-prefixed URL appears in the second
        // download-attempt log message. If absent: the .sh constructed
        // the wrong URL form and the test would fail above with exit 1
        // anyway — but echoing the URL gives diagnostic precision.
        output.ShouldContain($"v{version}/squid-tentacle-{version}-",
            customMessage: $"stdout MUST echo the v-prefixed download URL containing 'v{version}/squid-tentacle-{version}-'. " +
                          "Operators verify which URL form succeeded by reading this log.");

        // Sanity: the install actually completed end-to-end via the v-prefix path.
        // Assert the stable `squid-tentacle` entry point (resolves through `current`
        // in the versioned layout, or directly in a flat install) rather than the
        // version-specific binary path.
        File.Exists(Path.Combine(ctx.InstallDir, "squid-tentacle")).ShouldBeTrue(
            customMessage: $"squid-tentacle entry point MUST exist at {ctx.InstallDir}/squid-tentacle after v-prefix fallback install. " +
                          "If absent: .sh logged retry but never actually downloaded — retry construction may produce a malformed URL.");

        File.Exists("/usr/local/bin/squid-tentacle").ShouldBeTrue(
            customMessage: "/usr/local/bin/squid-tentacle symlink MUST exist after v-prefix fallback install — confirms post-extract steps ran the same way as the plain-URL happy path.");

        ctx.MarkClean();
    }

    // ========================================================================
    // A8.h-Linux — Re-running the installer is idempotent (must not fail
    //               on existing state)
    //
    // Production scenarios this pins:
    //   - Operator runs install-tentacle.sh twice to "refresh" or after a
    //     transient network failure
    //   - Fleet automation re-runs the installer on every machine boot
    //     (common pattern: cloud-init / Ansible / Salt invokes the
    //     installer; subsequent boots re-invoke for self-healing)
    //   - Operator pins a specific version, then re-runs to verify
    //     installation correctness
    //
    // Without this pin, regressions in idempotency ship silently:
    //   - Future polish adds an "already installed, error" check → fleet
    //     automation breaks on every machine after the first boot
    //   - tar xzf fails with EEXIST on a non-empty INSTALL_DIR → re-runs
    //     to repair partial installs become impossible
    //   - ln -sf regression → second run leaves stale symlink pointing
    //     to gone INSTALL_DIR
    //   - mkdir -p regression (someone changes to plain mkdir) → second
    //     run errors on existing /etc/squid-tentacle dir
    //
    // The .sh's design IS idempotent today (per code inspection):
    //   - mkdir -p (idempotent)
    //   - tar xzf (overwrites existing files)
    //   - chmod +x (overwrites)
    //   - ln -sf (overwrites symlink — `f` flag forces replace)
    //   - install_runtime_deps (idempotent — ldconfig pre-check short-circuits)
    //   - install -m 0755 -d /etc/apt/keyrings (idempotent)
    //
    // This test PINS that contract end-to-end so any future change that
    // accidentally breaks one of these idempotency invariants triggers a
    // CI failure.
    //
    // Test mechanism: stage tarball, run install twice in succession, assert:
    //   - Both runs exit 0
    //   - Both runs print "Verified: ... executable" (binary still functional)
    //   - Final state (binary + symlinks + dirs) matches single-install
    //   - No spurious error messages between runs
    //
    // Tier: 🟢 H. Reuses J.M.L.A.2 fixture + tarball builder; only adds
    // the second sequential RunInstallScript call.
    //
    // Expected runtime: ~2x J.M.L.A.2 (~1-2s; .sh is fast on warm cache).
    // ========================================================================

    [Fact]
    public void A8h_RerunInstaller_IdempotentlySucceeds()
    {
        if (!LinuxInstallScriptContext.IsAvailable) return;

        using var ctx = new LinuxInstallScriptContext();

        const string version = "1.6.0-rerun";
        var tarball = ctx.BuildInstallTarGz(version);
        ctx.Mirror.StagePreBuiltArchive(tarball);

        // ── Run 1: clean install ────────────────────────────────────────────
        var (exit1, output1) = ctx.RunInstallScript(version);

        exit1.ShouldBe(0,
            customMessage: $"first install run MUST succeed before idempotency can be tested. Got exit {exit1}.\noutput tail:\n{(output1.Length > 1000 ? "..." + output1.Substring(output1.Length - 1000) : output1)}");

        output1.ShouldContain("Verified: squid-tentacle executable",
            customMessage: "first run MUST log verification — sanity check before re-run.");

        File.Exists(Path.Combine(ctx.InstallDir, "squid-tentacle")).ShouldBeTrue("first run MUST install binary (stable squid-tentacle entry point, resolves through `current` when versioned)");
        File.Exists("/usr/local/bin/squid-tentacle").ShouldBeTrue("first run MUST create PATH symlink");

        // ── Run 2: re-run on existing state ────────────────────────────────
        // No cleanup between runs — the .sh's idempotency contract MUST
        // handle: existing INSTALL_DIR, existing symlinks, existing
        // /etc/squid-tentacle, existing /var/lib/squid-tentacle, existing
        // /etc/apt/keyrings.
        var (exit2, output2) = ctx.RunInstallScript(version);

        exit2.ShouldBe(0,
            customMessage: $"SECOND install run MUST succeed (idempotent contract). Got exit {exit2}. " +
                          $"If 1: regression in idempotency — likely tar xzf fails on existing files, OR ln -sf regressed to ln -s, OR a mkdir somewhere lost the -p flag. " +
                          $"If 2: arg parsing introduced a 'detect already installed' check that errors instead of proceeding. " +
                          $"output tail:\n{(output2.Length > 2000 ? "..." + output2.Substring(output2.Length - 2000) : output2)}");

        output2.ShouldContain("Verified: squid-tentacle executable",
            customMessage: "second run MUST also log verification — proves the binary is still runnable after re-extract. " +
                          "If absent: post-install verification step regressed OR the binary got corrupted by re-extraction.");

        // Reverse-assert: no obvious "already installed, abort" error.
        // Several common-but-bad regression patterns produce these strings.
        output2.ShouldNotContain("already installed",
            customMessage: "second run stdout MUST NOT contain 'already installed' — that signal indicates a regression where idempotency was broken by adding an error-on-existing-state check. " +
                          "Re-runs are a critical operator workflow (refresh, repair, fleet automation); they must succeed silently.");

        output2.ShouldNotContain("Error: install dir not empty",
            customMessage: "second run MUST NOT error on non-empty INSTALL_DIR. The .sh uses tar xzf which overwrites existing files; a regression to 'fail-if-not-empty' breaks every fleet refresh.");

        // Final state assertions — same as single-install. Re-running the versioned
        // installer replaces versions/<v> and repoints `current`, so assert the stable
        // entry point that survives the swap.
        File.Exists(Path.Combine(ctx.InstallDir, "squid-tentacle")).ShouldBeTrue(
            customMessage: $"squid-tentacle entry point MUST still exist at {ctx.InstallDir}/squid-tentacle after re-install. If absent: re-extract failed silently OR the current-pointer repoint dropped the binary mid-flight.");

        File.Exists("/usr/local/bin/squid-tentacle").ShouldBeTrue(
            customMessage: "/usr/local/bin/squid-tentacle MUST still exist after re-install. ln -sf overwrites; if symlink is gone, ln -sf regressed to plain ln (fails on existing target).");

        Directory.Exists("/etc/squid-tentacle").ShouldBeTrue("CONFIG_DIR persists across re-installs");
        Directory.Exists("/var/lib/squid-tentacle").ShouldBeTrue("STATE_DIR persists across re-installs");

        ctx.MarkClean();
    }

    // ========================================================================
    // A11.h-Linux — Sudoers + service-user happy path: install with
    //                CREATE_USER=yes creates the squid-tentacle system
    //                user AND installs a visudo-validated sudoers file
    //
    // This is THE prerequisite for the in-UI upgrade flow. The 11
    // upgrade-flow E2E tests in J.L.E.7-19 all use a custom systemd unit
    // running as the test user, but production runs the agent as the
    // dedicated `squid-tentacle` system user. The upgrade path's sudo
    // calls (systemd-run --scope, apt-get install squid-tentacle=*,
    // dpkg -i --force-downgrade, mv to /var/lib/squid-tentacle/...) ALL
    // require the matching sudoers file to be installed correctly.
    //
    // Without this E2E pin, regressions in any of the following ship
    // silently (operator's first upgrade attempt is the catch site, and
    // by then they've already deployed the broken installer to the fleet):
    //
    //   - Sudoers template's heredoc breaks (e.g. unescaped backtick
    //     introduced — caught a real prod bug pinned by
    //     InstallTentacleSudoersTests unit; this test confirms the unit's
    //     pin actually flows through the .sh's heredoc + visudo chain
    //     end-to-end)
    //   - visudo -c is removed/replaced with no validation → bad sudoers
    //     gets written → first upgrade prompts for password and hangs
    //   - SERVICE_USER detection regresses → sudoers block skipped even
    //     though useradd succeeded → upgrade prompts for password
    //   - useradd flag drift (e.g. --no-create-home dropped) → /home/
    //     pollution; test's user enumeration catches this
    //
    // Existing coverage:
    //   - InstallTentacleSudoersTests (unit) validates the GENERATED
    //     sudoers content shape
    //   - This test confirms the WHOLE CHAIN: .sh's heredoc renders →
    //     temp file passes visudo -c → moves to /etc/sudoers.d/ →
    //     operator-visible "Installed upgrade sudoers rule" log line
    //
    // Test mechanism: re-run install with CREATE_USER=yes (overrides the
    // fixture's default CREATE_USER=no), assert:
    //   - exit 0
    //   - getent passwd squid-tentacle returns the system user
    //   - /etc/sudoers.d/squid-tentacle-upgrade exists with mode 0440
    //   - file content has expected sudoers rule prefix
    //   - stdout logs "Created system user: squid-tentacle"
    //   - stdout logs "Installed upgrade sudoers rule" (NOT "Warning:
    //     generated sudoers rule failed validation")
    //
    // Cleanup matrix already handles userdel + sudoers rm in fixture's
    // Dispose (J.M.L.A.5 added userdel).
    //
    // Tier: 🟢 H (Rule 12.4) — drives real .sh + real useradd + real
    // visudo + real /etc/sudoers.d/. Heaviest install test
    // because it actually mutates the system identity DB.
    //
    // Expected runtime: ~5-10s.
    // ========================================================================

    [Fact]
    public void A11h_SudoersAndServiceUserInstalled_VisudoValidates()
    {
        if (!LinuxInstallScriptContext.IsAvailable) return;

        using var ctx = new LinuxInstallScriptContext();

        const string version = "1.6.0-sudoers";
        var tarball = ctx.BuildInstallTarGz(version);
        ctx.Mirror.StagePreBuiltArchive(tarball);

        // Override fixture default: enable user + sudoers creation.
        // Fixture default is CREATE_USER=no (smaller pollution surface
        // for most install tests); this test exercises the real
        // production path that depends on the system user existing.
        // The helper-only sudoers layout is written only for a server that advertises the capability: stand one up
        // (the real production capability name; an older server would get the legacy layout, see
        // InstallTentaclePrivilegeLayoutSelectionTests).
        using var capableServer = new System.Net.HttpListener();
        var serverPort = new Random().Next(20000, 40000);
        capableServer.Prefixes.Add($"http://127.0.0.1:{serverPort}/");
        capableServer.Start();
        _ = Task.Run(async () =>
        {
            while (capableServer.IsListening)
            {
                try
                {
                    var c = await capableServer.GetContextAsync();
                    var body = System.Text.Encoding.UTF8.GetBytes("{\"required\":false,\"capabilities\":[\"privilege-helper-upgrade\"]}");
                    await c.Response.OutputStream.WriteAsync(body);
                    c.Response.Close();
                }
                catch { return; }
            }
        });

        var (exitCode, output) = ctx.RunInstallScript(version, extraEnv: new Dictionary<string, string>
        {
            ["CREATE_USER"] = "yes",
            ["SQUID_SERVER_URL"] = $"http://127.0.0.1:{serverPort}"
        });

        exitCode.ShouldBe(0,
            customMessage: $"sudoers + service-user install MUST exit 0. Got exit {exitCode}. " +
                          $"If 1: useradd or sudoers visudo failed mid-flight. " +
                          $"output tail (last 2k chars):\n{(output.Length > 2000 ? "..." + output.Substring(output.Length - 2000) : output)}");

        // ── Service user assertions ────────────────────────────────────────
        // `getent passwd squid-tentacle` returns 0 if the user exists. The
        // .sh's useradd is conditional on `getent passwd $SERVICE_USER`
        // failing (i.e. user doesn't exist) — first install run should
        // create it.
        var getentPsi = new System.Diagnostics.ProcessStartInfo
        {
            FileName = "getent",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        getentPsi.ArgumentList.Add("passwd");
        getentPsi.ArgumentList.Add("squid-tentacle");

        using (var getent = System.Diagnostics.Process.Start(getentPsi))
        {
            getent.ShouldNotBeNull();
            var getentStdout = getent.StandardOutput.ReadToEnd();
            getent.WaitForExit(5_000).ShouldBeTrue("getent must complete within 5s");
            getent.ExitCode.ShouldBe(0,
                customMessage: $"squid-tentacle system user MUST exist after install with CREATE_USER=yes. " +
                              $"`getent passwd squid-tentacle` exited {getent.ExitCode}. " +
                              "If non-zero: useradd silently failed (likely missing on the host, OR --system flag rejected). " +
                              "Production impact: agent runs as root instead of the dedicated system user — privilege containment broken.");

            // Operator-meaningful flags from useradd's invocation:
            //   --shell /usr/sbin/nologin → prevents interactive login as
            //     the service user (security-critical: a compromised
            //     script payload can't pivot to interactive shell).
            //   --no-create-home → prevents /home/<user> dir CREATION on
            //     disk (NOT the home FIELD in /etc/passwd, which still
            //     defaults to /home/<user> per useradd convention).
            //
            // J.M.L.A.5 first runner caught the test asserting the WRONG
            // contract: I'd asserted home FIELD wasn't /home/squid-tentacle,
            // but useradd DOES set that field to the default; only the
            // directory creation is suppressed by --no-create-home. The
            // operator-meaningful check is the directory's absence.
            getentStdout.ShouldContain("/usr/sbin/nologin",
                customMessage: $"squid-tentacle's shell MUST be /usr/sbin/nologin (per .sh's `useradd --shell /usr/sbin/nologin`). " +
                              $"This is the security-critical flag — interactive login as the service user must be impossible. " +
                              $"If absent: --shell flag regressed → compromised payload could pivot to interactive shell. " +
                              $"getent stdout: {getentStdout.Trim()}");
        }

        // --no-create-home actual contract: the /home/squid-tentacle
        // DIRECTORY must not be created on disk. The home FIELD in
        // /etc/passwd defaults to /home/<user> regardless (separate
        // useradd convention). Operator impact of broken --no-create-home:
        // /home/squid-tentacle gets created (default mode 0700), polluting
        // /home/, and potentially confusing operators who think the
        // service user has an actual home.
        Directory.Exists("/home/squid-tentacle").ShouldBeFalse(
            customMessage: "/home/squid-tentacle directory MUST NOT exist after install (per useradd's `--no-create-home` flag). " +
                          "If present: --no-create-home flag regressed in install-tentacle.sh → fleet pollution + operator confusion.");

        // Operator-visible "Created system user" log MUST appear (proves
        // useradd actually ran in this invocation, not idempotent skip).
        output.ShouldContain("Created system user: squid-tentacle",
            customMessage: $"stdout MUST log 'Created system user: squid-tentacle' on the first install run that creates the user. " +
                          $"If absent: useradd block skipped (perhaps user already existed pre-test, but cleanup matrix should have removed it).");

        // ── Sudoers assertions ─────────────────────────────────────────────
        // Order matters: check the success/failure log lines BEFORE the
        // file-existence check. If visudo rejected the generated content,
        // the .sh emits a "Warning: ... failed validation" line + visudo
        // stderr — the sudoers file is then absent, but the diagnostic
        // tells us WHY. Asserting on stdout first surfaces the root cause
        // rather than just "file missing".
        const string sudoersPath = "/etc/sudoers.d/squid-tentacle-upgrade";

        // If the sudoers block was reached AT ALL, exactly one of these
        // two log lines should appear. If neither: the block was skipped
        // entirely (probably `[ -d /etc/sudoers.d ]` returned false, or
        // SERVICE_USER didn't get created upstream).
        var sudoersBlockRan = output.Contains("Installed upgrade sudoers rule")
            || output.Contains("Warning: generated sudoers rule failed validation");
        sudoersBlockRan.ShouldBeTrue(
            customMessage: $"sudoers block MUST have run (block at .sh line 391). Neither success-log nor failure-warning appeared in stdout. " +
                          $"If absent: SERVICE_USER squid-tentacle wasn't created upstream OR /etc/sudoers.d doesn't exist. " +
                          $"FULL .sh stdout:\n{output}");

        // Use sudo-wrapped existence check: /etc/sudoers.d/ is mode 0750
        // root:root, so the test process (non-root) can't stat files
        // under it via File.Exists. J.M.L.A.5.3 first runner caught this:
        // .sh's stdout said "Installed upgrade sudoers rule" but
        // File.Exists returned false because the runner user couldn't
        // traverse /etc/sudoers.d/.
        LinuxInstallScriptContext.SudoFileExists(sudoersPath).ShouldBeTrue(
            customMessage: $"sudoers file MUST exist at {sudoersPath} after install with SERVICE_USER created. " +
                          "If absent: visudo -c rejected the generated content (template bug — operator-visible 'Warning: generated sudoers rule failed validation' should appear in stdout). " +
                          "Production impact: in-UI upgrades hang on password prompt forever." +
                          $"\n\nFULL .sh stdout (so we can see WHY visudo rejected):\n{output}");

        // Verify the visudo path actually fired SUCCESSFULLY — log line
        // distinguishes from the failure-mode message that .sh emits if
        // visudo -c rejects.
        output.ShouldContain("Installed upgrade sudoers rule",
            customMessage: $"stdout MUST contain 'Installed upgrade sudoers rule' confirming visudo -c accepted the generated content + the file was moved to {sudoersPath}. " +
                          $"If absent: .sh logged the failure-path message instead — visudo rejected the heredoc-rendered content (likely template regression: e.g. unescaped backtick, malformed colon). " +
                          $"output tail:\n{(output.Length > 2000 ? "..." + output.Substring(output.Length - 2000) : output)}");

        // Reverse-assert: failure-path message MUST NOT appear (catches
        // the case where .sh logs both — proceed-with-warning AND install).
        output.ShouldNotContain("Warning: generated sudoers rule failed validation",
            customMessage: "stdout contains visudo-validation-failure warning — install proceeded but sudoers wasn't actually installed. " +
                          "Production impact: agent's first upgrade hangs on password prompt because sudoers file is absent.");

        // Mode 0440 is required by visudo to load the file. .sh's `chmod
        // 440 ${SUDOERS_FILE}.tmp` sets this before mv. Same permission-
        // boundary issue as File.Exists — must use sudo wrapper to read
        // the mode under /etc/sudoers.d/.
        var sudoersMode = LinuxInstallScriptContext.SudoFileMode(sudoersPath);
        sudoersMode.ShouldBe("440",
            customMessage: $"sudoers file mode MUST be 0440 (user-read + group-read, no execute, no other). Got '{sudoersMode}'. " +
                          "If wrong: visudo at runtime ignores the file (logs 'unsafe permissions' warning) and the rule has no effect. " +
                          "Operator impact: in-UI upgrade hangs on password prompt despite the file being on disk.");

        // Sanity: file content has expected sudoers rule prefix. The full
        // shape is unit-tested by InstallTentacleSudoersTests; here we
        // just confirm the heredoc rendered SOME plausible sudoers content.
        // Same permission-boundary fix: use sudo cat instead of File.ReadAllText.
        var sudoersContent = LinuxInstallScriptContext.SudoReadAllText(sudoersPath);
        sudoersContent.ShouldNotBeNullOrEmpty(
            customMessage: $"sudo cat of {sudoersPath} returned empty content. Either file is empty (heredoc rendered nothing) OR sudo wrapper failed. " +
                          $"FULL .sh stdout:\n{output}");

        sudoersContent.ShouldContain("squid-tentacle ALL=(root) NOPASSWD:",
            customMessage: $"sudoers file content MUST contain at least one 'squid-tentacle ALL=(root) NOPASSWD:' rule. " +
                          $"If absent: heredoc didn't expand SERVICE_USER, OR template regressed. " +
                          $"Content (first 500 chars):\n{sudoersContent.Substring(0, Math.Min(500, sudoersContent.Length))}");

        // The grant must NOT contain generic escalations: every deployment script runs as this user, so
        // `sudo systemd-run ... *`, wildcard apt/dpkg/dnf/mv/chown rules are a root shell for any script.
        var ruleLines = sudoersContent.Split('\n').Where(l => !l.TrimStart().StartsWith('#') && l.Contains("NOPASSWD:")).ToList();

        ruleLines.Any(l => l.Contains("systemd-run")).ShouldBeFalse("sudoers must not grant systemd-run (runs any command as root)");
        ruleLines.Any(l => l.Contains('*')).ShouldBeFalse("sudoers must contain no wildcard rule (a glob also matches an extra argument such as a local .deb)");

        // ── Helper layout: package installation only through upgrade-priv ───────────────
        // The runner's default sudo is sudo-rs (ubuntu-latest = 26.04), which rejects argument wildcards, so the
        // grant is a bare path. In the helper layout the ONLY package-installation path is the upgrade-priv helper's
        // package-install verb: a standalone package-install helper is neither installed nor granted, because an
        // older Squid server that only knows it would install the new package and then fail to restart the host.
        const string standaloneHelperPath = "/usr/libexec/squid-tentacle/package-install";

        sudoersContent.ShouldNotContain(standaloneHelperPath,
            customMessage: "the helper layout must NOT grant the standalone package-install helper (see the comment above).");
        LinuxInstallScriptContext.SudoFileExists(standaloneHelperPath).ShouldBeFalse(
            customMessage: "the helper layout must not install the standalone package-install helper.");
        LinuxInstallScriptContext.SudoFileOwnership("/usr/libexec/squid-tentacle").ShouldBe("root:root:755",
            customMessage: "the helpers' directory MUST be root-owned so the service user cannot swap a helper out.");

        const string privHelperPath = "/usr/libexec/squid-tentacle/upgrade-priv";

        sudoersContent.ShouldContain($"squid-tentacle ALL=(root) NOPASSWD: {privHelperPath}\n",
            customMessage: "sudoers MUST grant the upgrade-priv helper as a bare path (no arguments, no '*').");
        LinuxInstallScriptContext.SudoFileOwnership(privHelperPath).ShouldBe("root:root:755",
            customMessage: "the upgrade-priv helper MUST be root-owned 0755.");
        LinuxInstallScriptContext.SudoListAsUser("squid-tentacle", privHelperPath, "ping").ShouldBe(0,
            customMessage: "host sudo MUST let the service user run the upgrade-priv helper — check `sudo -u squid-tentacle sudo -n -l " + privHelperPath + " ping` manually.");
        LinuxInstallScriptContext.SudoListAsUser("squid-tentacle", privHelperPath, "package-install", "apt", "1.6.0").ShouldBe(0,
            customMessage: "host sudo MUST let the service user run the package-install verb — check `sudo -u squid-tentacle sudo -n -l " + privHelperPath + " package-install apt 1.6.0` manually.");
        LinuxInstallScriptContext.SudoListAsUser("squid-tentacle", "/usr/bin/systemd-run", "--scope", "--collect", "--quiet", "/bin/true").ShouldNotBe(0,
            customMessage: "host sudo MUST NOT let the service user run systemd-run: that is a root shell for every deployment script.");

        output.ShouldNotContain("Warning: sudo does not grant",
            customMessage: "the installer's post-install sudo self-check flagged a rule that parses but never matches on this host.");

        ctx.MarkClean();
    }

    // ========================================================================
    // A1.h-default-Linux — `--version latest` (the documented one-liner default)
    //
    // This is the documented operator one-liner:
    //
    //   curl -fsSL .../install-tentacle.sh | sudo bash
    //
    // No --version argument → VERSION defaults to "latest" → .sh uses
    // a DIFFERENT URL form than --version X.Y.Z:
    //
    //   URL = ${DOWNLOAD_BASE}/latest/download/${BINARY_NAME}-${RID}.tar.gz
    //
    // (No v-prefix retry; only one URL form attempted.) This URL pattern
    // matches GitHub's `/releases/latest/download/` redirect, which
    // resolves to whatever tag is marked as "latest" in the GitHub UI.
    //
    // Real-world driver: this is THE most-used install path in fleet
    // bootstrap automation (cloud-init / Ansible / Salt). The .sh's
    // tagged-version path (--version 1.6.0) is for reproducibility-
    // sensitive operators; the LATEST path is for "give me whatever's
    // current".
    //
    // Without this test, regressions in the latest-only code path ship
    // silently:
    //   - VERSION default changes from "latest" → fleet bootstrap
    //     suddenly requires --version arg (deployment automation breaks)
    //   - Latest URL pattern changes (e.g. /latest/download/ → /releases/latest/)
    //     → mirror compatibility breaks for air-gap operators
    //   - The latest-path-specific download_ok call regresses → fleet
    //     boots stop installing
    //
    // Test mechanism: stage tarball, invoke install with version=latest,
    // assert exit 0 + log echoes the latest URL pattern + binary installed.
    //
    // Why this isn't covered by J.M.L.A.2 (--version 1.6.0): different
    // URL pattern, different code branch. Per the .sh's structure:
    //
    //   if [ "$VERSION" = "latest" ]; then
    //     URL="${DOWNLOAD_BASE}/latest/download/..."
    //     # single attempt, no v-prefix retry
    //   else
    //     URL_PLAIN=...
    //     URL_V_PREFIXED=...
    //     # retry with v-prefix on 404
    //   fi
    //
    // Tier: 🟢 H. Reuses fixture; only the version arg differs.
    // Expected runtime: ~1-2s.
    // ========================================================================

    [Fact]
    public void A1hDefault_LatestVersion_DownloadsViaLatestUrlPattern()
    {
        if (!LinuxInstallScriptContext.IsAvailable) return;

        using var ctx = new LinuxInstallScriptContext();

        // For VERSION=latest, .sh hits /latest/download/squid-tentacle-${RID}.tar.gz.
        // Mirror's StagePreBuiltArchive serves any URL — so the latest path
        // resolves to our staged tarball. No retry, no v-prefix.
        const string latestVersion = "latest";
        var tarball = ctx.BuildInstallTarGz("latest-test");
        ctx.Mirror.StagePreBuiltArchive(tarball);

        var (exitCode, output) = ctx.RunInstallScript(latestVersion);

        exitCode.ShouldBe(0,
            customMessage: $"latest-version install MUST succeed. Got exit {exitCode}. " +
                          $"If 1: download from /latest/download/ URL failed (mirror not serving that path? URL pattern regressed in .sh?). " +
                          $"output tail (last 2k chars):\n{(output.Length > 2000 ? "..." + output.Substring(output.Length - 2000) : output)}");

        // Operator-visible URL log MUST show the LATEST pattern (NOT the
        // tagged-version pattern). Pin the URL form so a future regression
        // that switches to the tagged-version path on VERSION=latest is
        // caught (different URL → different mirror path → unknown-path
        // 404 from any mirror that doesn't serve both forms).
        output.ShouldContain("/latest/download/squid-tentacle-",
            customMessage: $"stdout MUST echo the /latest/download/ URL pattern when VERSION=latest. " +
                          $"If absent: .sh switched to a different URL form (e.g. /download/latest/, /releases/latest/) — air-gap mirror operators would need to reconfigure their layout. " +
                          $"output tail:\n{(output.Length > 2000 ? "..." + output.Substring(output.Length - 2000) : output)}");

        // Reverse-assert: the v-prefix retry log line MUST NOT appear.
        // For VERSION=latest, the .sh has only ONE URL attempt — no v-
        // prefix fallback. If "retrying with 'v..." appears, the .sh's
        // version branching regressed and latest is being treated like
        // a tagged version.
        output.ShouldNotContain("retrying with 'v",
            customMessage: "VERSION=latest must NOT trigger the v-prefix retry log line — that retry is for tagged-version installs only (different code branch in .sh). " +
                          "If present: version branching regressed.");

        // Operator-visible: "Installation Complete" banner — pins the .sh's
        // success contract is the same shape regardless of version path.
        output.ShouldContain("Installation Complete",
            customMessage: "stdout MUST contain 'Installation Complete' even on the latest path — operators tail this banner for confirmation regardless of version arg.");

        // Final state: binary installed (assert the stable squid-tentacle entry point,
        // which resolves through `current` in the versioned layout).
        File.Exists(Path.Combine(ctx.InstallDir, "squid-tentacle")).ShouldBeTrue(
            customMessage: $"squid-tentacle entry point MUST exist at {ctx.InstallDir}/squid-tentacle after latest-version install.");

        File.Exists("/usr/local/bin/squid-tentacle").ShouldBeTrue(
            customMessage: "/usr/local/bin/squid-tentacle symlink MUST exist after latest-version install — confirms post-extract steps ran the same way as tagged-version paths.");

        ctx.MarkClean();
    }
}
