using System.Diagnostics;

namespace Squid.E2ETests.Deployments.Publishing;

/// <summary>Whether this machine can run the tests that need bash and a Docker daemon. Without one they are skipped on a developer's machine, and fail on GitHub, where a skipped test would look like a passed one.</summary>
public static class DockerHost
{
    private static readonly Lazy<bool> Answers = new(Probe);

    public static bool IsUsable() => IsUsable(Answers.Value, Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true" && !OperatingSystem.IsWindows());

    public static bool IsUsable(bool answers, bool isRequired)
    {
        if (!answers && isRequired)
            throw new InvalidOperationException("These tests need a Docker daemon, and 'docker info' did not succeed within 30 seconds. Check the Docker of this runner.");

        return answers;
    }

    // Its own short wait: a Docker that hangs is no Docker.
    private static bool Probe()
    {
        if (OperatingSystem.IsWindows() || !File.Exists("/bin/bash")) return false;

        using var probe = Process.Start(new ProcessStartInfo("/bin/bash", ["-c", "docker info >/dev/null 2>&1"]))!;

        if (probe.WaitForExit(30_000)) return probe.ExitCode == 0;

        probe.Kill(entireProcessTree: true);

        return false;
    }
}
