using System.Diagnostics;
using System.IO;
using System.Linq;
using Squid.Core.Services.Git;
using Squid.Core.Services.Git.Exceptions;
using Squid.Core.Settings.Git;
using Squid.Message.Enums;

namespace Squid.UnitTests.Services.Git;

/// <summary>What surrounds a Git command. An alias that runs a shell command shows, from inside Git, the environment and the limits its children get.</summary>
[Collection(GitHttpsServerCollection.Name)]
public sealed class GitProcessTests(GitHttpsServer server) : IDisposable
{
    private static readonly GitProcessOptions Options = new(TimeSpan.FromSeconds(60));

    private readonly string _directory = Directory.CreateTempSubdirectory("squid-git-test-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GitSeesNothingOfTheServersEnvironment_ExceptTheProxyWhenAsked(bool useProxy)
    {
        if (OperatingSystem.IsWindows()) return;

        var previous = Environment.GetEnvironmentVariable("no_proxy");

        Environment.SetEnvironmentVariable("SQUID_GIT_TEST_SECRET", "planted");
        Environment.SetEnvironmentVariable("no_proxy", "planted.example");

        try
        {
            var lines = (await ShellAsync("env", Options with { UseProxy = useProxy })).Output.Split('\n');

            lines.ShouldNotContain(l => l.StartsWith("SQUID_GIT_TEST_SECRET="));
            lines.Contains("no_proxy=planted.example").ShouldBe(useProxy);
            lines.ShouldContain($"HOME={_directory}");
        }
        finally
        {
            Environment.SetEnvironmentVariable("SQUID_GIT_TEST_SECRET", null);
            Environment.SetEnvironmentVariable("no_proxy", previous);
        }
    }

    [Theory]
    [InlineData("credential.helper", "")]
    [InlineData("http.proxy", "")]
    [InlineData("http.followredirects", "false")]
    [InlineData("protocol.allow", "never")]
    [InlineData("protocol.https.allow", "always")]
    public async Task GitRunsWithTheSafeConfiguration(string key, string expected)
    {
        var result = await GitProcess.RunAsync(_directory, ["config", "--get", key], Options, CancellationToken.None);

        result.ExitCode.ShouldBe(0);
        result.Output.TrimEnd().ShouldBe(expected);
    }

    [Fact]
    public async Task GitRefusesEveryProtocolButHttps()
    {
        new TestRepository(Path.Combine(_directory, "local")).Commit("first", ("a.txt", "1"));

        var result = await GitProcess.RunAsync(_directory, ["ls-remote", new Uri(Path.Combine(_directory, "local")).AbsoluteUri], Options, CancellationToken.None);

        result.ExitCode.ShouldNotBe(0);
        result.Error.ShouldContain("not allowed");
    }

    [Fact]
    public async Task APinnedHost_IsReachedAtThePinnedAddress()
    {
        if (!await CanPinAsync()) return;

        var name = "app-" + Guid.NewGuid().ToString("N");
        var port = new Uri(server.Url).Port;

        server.Create(name, ("a.txt", "1"));

        var result = await GitProcess.RunAsync(_directory, ["ls-remote", $"https://{GitHttpsServer.PinnedHost}:{port}/{name}.git", "HEAD"],
            Options with { Resolve = $"{GitHttpsServer.PinnedHost}:{port}:127.0.0.1" }, CancellationToken.None);

        result.ExitCode.ShouldBe(0, result.Error);
        result.Output.ShouldContain("HEAD");
    }

    // The shell that starts Git reports a missing Git with this code.
    [Fact]
    public async Task AMissingGit_SaysSo()
    {
        if (OperatingSystem.IsWindows()) return;

        (await Should.ThrowAsync<GitSourceException>(() => ShellAsync("exit 127", Options))).Kind.ShouldBe(GitSourceErrorKind.GitUnavailable);
    }

    // Only a Git older than 2.37 can show this. Without a network the name fails first.
    [Fact]
    public async Task AGitThatCannotPin_IsNotUsedForAnUntrustedHost()
    {
        if (await CanPinAsync()) return;

        var failure = await Should.ThrowAsync<GitSourceException>(() => new GitRemoteReader(new GitSourceSetting()).ResolveAsync(new GitSource("https://example.com/a.git", "main"), CancellationToken.None));

        failure.Kind.ShouldBeOneOf(GitSourceErrorKind.GitUnavailable, GitSourceErrorKind.HostNotFound);
    }

    // Linux only: macOS does not let a process limit its data size.
    [Fact]
    public async Task AChildThatAsksForTooMuchMemory_IsRefusedIt()
    {
        if (!OperatingSystem.IsLinux()) return;

        (await ShellAsync("ulimit -d", Options)).Output.Trim().ShouldBe((1024 * 1024).ToString());
        (await ShellAsync("dd if=/dev/zero of=/dev/null bs=1M count=1", Options)).ExitCode.ShouldBe(0);
        (await ShellAsync("dd if=/dev/zero of=/dev/null bs=1500M count=1", Options)).ExitCode.ShouldNotBe(0, "dd holds one block in memory, so only the limit can refuse it");
    }

    [Fact]
    public async Task ADirectoryThatGrowsTooLarge_StopsTheCommandWhileItRuns()
    {
        if (OperatingSystem.IsWindows()) return;

        var watch = Stopwatch.StartNew();
        var failure = await Should.ThrowAsync<GitSourceException>(() => ShellAsync("head -c 3000000 /dev/zero > big; sleep 50", Options with { MaxDirectoryBytes = 1_000_000 }));

        failure.Kind.ShouldBe(GitSourceErrorKind.TooLarge);
        watch.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(30), "the command itself takes 50 s, so it was not stopped while running");
    }

    [Fact]
    public async Task ACommandThatTimesOut_LeavesNoProcessBehind()
    {
        if (OperatingSystem.IsWindows()) return;

        var failure = await Should.ThrowAsync<GitSourceException>(() => ShellAsync("echo $$ > pid; exec sleep 50", new GitProcessOptions(TimeSpan.FromSeconds(5))));

        failure.Kind.ShouldBe(GitSourceErrorKind.TimedOut);

        var id = int.Parse(await File.ReadAllTextAsync(Path.Combine(_directory, "pid")));

        for (var i = 0; i < 50 && IsRunning(id); i++) await Task.Delay(100);

        IsRunning(id).ShouldBeFalse($"process {id} still runs after its command timed out");
    }

    private Task<GitProcessResult> ShellAsync(string command, GitProcessOptions options) => GitProcess.RunAsync(_directory, ["-c", $"alias.in-git=!{command}", "in-git"], options, CancellationToken.None);

    private async Task<bool> CanPinAsync() => (await GitProcess.RunAsync(_directory, ["help", "--config"], Options, CancellationToken.None)).Output.Contains("http.curloptResolve");

    private static bool IsRunning(int id)
    {
        try
        {
            using var process = Process.GetProcessById(id);

            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }
}
