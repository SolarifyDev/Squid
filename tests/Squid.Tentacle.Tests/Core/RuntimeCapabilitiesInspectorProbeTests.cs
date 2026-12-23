using System.Diagnostics;
using Shouldly;
using Squid.Tentacle.Core;
using Xunit;

namespace Squid.Tentacle.Tests.Core;

/// <summary>Fidelity: HIGH. What the agent says about its host, asked of the host the test runs on.</summary>
public class RuntimeCapabilitiesInspectorProbeTests
{
    [Fact]
    public void Inspect_NamesTheShellsOfThisHost()
    {
        var metadata = RuntimeCapabilitiesInspector.Inspect();
        var shells = metadata[RuntimeCapabilitiesInspector.MetaInstalledShells].Split(',', StringSplitOptions.RemoveEmptyEntries);
        var expected = OperatingSystem.IsWindows() ? new[] { "powershell", "cmd" } : new[] { "pwsh", "bash", "sh" }.Where(IsOnPath).ToArray();

        shells.ShouldNotBeEmpty();
        expected.ShouldBeSubsetOf(shells);
        metadata[RuntimeCapabilitiesInspector.MetaDefaultShell].ShouldBeOneOf(shells);
    }

    [Fact]
    public void Inspect_NamesTheRolesOfThisHost()
    {
        if (!OperatingSystem.IsLinux()) return;

        var roles = RuntimeCapabilitiesInspector.Inspect()[RuntimeCapabilitiesInspector.MetaInstalledRoles].Split(',', StringSplitOptions.RemoveEmptyEntries);

        roles.Contains("systemd").ShouldBe(IsOnPath("systemctl"));
    }

    // journald runs on every host that systemd booted; elsewhere systemctl cannot say anything about units.
    [Fact]
    public void ASystemdUnit_IsInstalledOrNot_AsSystemdSays()
    {
        if (!Directory.Exists("/run/systemd/system")) return;

        RuntimeCapabilitiesInspector.IsSystemdUnitInstalled("systemd-journald").ShouldBeTrue("check `systemctl status systemd-journald`");
        RuntimeCapabilitiesInspector.IsSystemdUnitInstalled($"squid-{Guid.NewGuid():N}").ShouldBeFalse();
    }

    [Theory]
    [InlineData("exit 0", 0)]
    [InlineData("exit 3", 3)]
    [InlineData("command -v 'sh'", 0)]
    public void AShellCommand_RunsAsWritten(string command, int exitCode)
    {
        if (OperatingSystem.IsWindows()) return;

        RuntimeCapabilitiesInspector.ExitCodeInShell(command).ShouldBe(exitCode);
    }

    // A probe that never answers (systemctl waiting for its bus) must not keep the agent from starting.
    [Fact]
    public void AShellCommandThatHangs_IsGivenUp()
    {
        if (OperatingSystem.IsWindows()) return;

        var clock = Stopwatch.StartNew();

        Should.Throw<TimeoutException>(() => RuntimeCapabilitiesInspector.ExitCodeInShell("sleep 60; exit 0"));
        clock.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(30));
    }

    private static bool IsOnPath(string name) => (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(':', StringSplitOptions.RemoveEmptyEntries).Any(folder => File.Exists(Path.Combine(folder, name)));
}
