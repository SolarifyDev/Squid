using Squid.Core.Services.Git;
using Squid.Core.Settings.Git;
using Squid.Message.Models.Git;
using Squid.UnitTests.Services.Git;
using Shouldly;
using Xunit;

namespace Squid.E2ETests.Deployments.Publishing;

/// <summary>
/// Fidelity tier: HIGH. A real Git server, the real snapshot, the target's own <c>unzip</c> and the real <c>docker build</c>. Links are made or refused by whichever <c>unzip</c> is there, so the test first shows that this
/// one makes them.
/// </summary>
[Trait("Category", "PublishRecipeDockerE2E")]
public sealed class GitLinksDockerE2ETests : PublishRecipeDockerTest, IAsyncLifetime
{
    private static readonly TimeSpan Limit = TimeSpan.FromMinutes(3);

    private readonly GitHttpsServer _server = new();
    private readonly string _directory = Directory.CreateTempSubdirectory("squid-links-").FullName;
    private readonly string _image = $"squid-links-{Guid.NewGuid():N}";

    public Task InitializeAsync() => _server.InitializeAsync();

    public async Task DisposeAsync()
    {
        if (OperatingSystem.IsLinux()) Run("docker", ["rmi", "--force", _image], null, Limit);

        await _server.DisposeAsync();
        Directory.Delete(_directory, recursive: true);
    }

    [Fact]
    public async Task WhatIsBuiltFromARepository_HoldsNoLinkThatLeadsOutOfIt()
    {
        if (!OperatingSystem.IsLinux()) return;

        var repository = _server.Create("app", ("app/Dockerfile", $"FROM {BuiltImage}\nCOPY . /app\n"), ("app/index.html", "hello"), ("outside.txt", "x"));

        repository.CommitLinks(("app/up", "../outside.txt"), ("app/site", _directory), ("app/deep/up", "../../outside.txt"), ("app/near", "index.html"), ("app/deep/near", "../index.html"));

        var unfiltered = Path.Combine(_directory, "unfiltered.zip");
        repository.Git("archive", "--format=zip", "-o", unfiltered, "HEAD:app");
        LinksIn(Unzip(unfiltered, "unfiltered")).ShouldBe(["deep/near", "deep/up", "near", "site", "up"], "this machine's unzip makes no links, so the test would show nothing");

        var zip = Path.Combine(_directory, "source.zip");
        var setting = new GitSourceSetting { TrustedHosts = ["localhost"] };
        await new GitSnapshotWriter(new GitRemoteReader(setting), setting).WriteAsync(new GitLocation(new GitSource($"{_server.Url}/app.git"), "app"), zip, CancellationToken.None);

        var unpacked = Unzip(zip, "unpacked");
        LinksIn(unpacked).ShouldBe(["deep/near", "near"]);

        Succeed("docker", "build", "--quiet", "--tag", _image, unpacked);
        Lines(InTheImage("find /app -type l | sort")).ShouldBe(["/app/deep/near", "/app/near"]);
        Lines(InTheImage("cat /app/near; echo; cat /app/deep/near")).ShouldBe(["hello", "hello"]);
    }

    private string InTheImage(string command) => Succeed("docker", "run", "--rm", _image, "sh", "-c", command);

    private string Unzip(string zip, string name)
    {
        var directory = Directory.CreateDirectory(Path.Combine(_directory, name)).FullName;

        Succeed("unzip", "-q", "-o", zip, "-d", directory);

        return directory;
    }

    private static string[] LinksIn(string directory) => Lines(Succeed("find", directory, "-type", "l", "-printf", "%P\\n")).Order(StringComparer.Ordinal).ToArray();

    // Run writes an empty line when either of the two outputs ends, and the one for errors can end between two lines of the other.
    private static string[] Lines(string output) => output.Split('\n', StringSplitOptions.RemoveEmptyEntries);

    private static string Succeed(string file, params string[] arguments)
    {
        var run = Run(file, arguments, null, Limit);

        run.ExitCode.ShouldBe(0, $"{file} {string.Join(' ', arguments)}: {run.Output}");

        return run.Output;
    }
}
