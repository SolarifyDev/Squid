using System.IO;
using System.IO.Compression;
using System.Linq;
using Squid.Core.Services.Git;
using Squid.Core.Services.Git.Exceptions;
using Squid.Core.Settings.Git;
using Squid.Message.Enums;

namespace Squid.UnitTests.Services.Git;

/// <summary>The reader and the snapshot writer against a real Git server over HTTPS.</summary>
[Collection(GitHttpsServerCollection.Name)]
public sealed class GitRemoteReaderTests(GitHttpsServer server) : IDisposable
{
    private readonly GitSourceSetting _setting = new() { TrustedHosts = ["localhost"] };
    private readonly string _output = Directory.CreateTempSubdirectory("squid-git-test-").FullName;
    private readonly string _name = "app-" + Guid.NewGuid().ToString("N");

    private string Url => $"{server.Url}/{_name}.git";

    private string Zip => Path.Combine(_output, "source.zip");

    private GitRemoteReader Reader => new(_setting);

    public void Dispose() => Directory.Delete(_output, recursive: true);

    [Fact]
    public async Task Resolve_WithoutAReference_TakesTheDefaultBranch()
    {
        var repository = server.Create(_name, ("a.txt", "1"));

        repository.Git("branch", "-m", "trunk");
        repository.Git("symbolic-ref", "HEAD", "refs/heads/trunk");

        var revision = await Reader.ResolveAsync(new GitSource(Url), CancellationToken.None);

        revision.Reference.ShouldBe("trunk");
        revision.Commit.ShouldBe(repository.Git("rev-parse", "HEAD"));
    }

    [Theory]
    [InlineData("feature/one")]
    [InlineData("v1.0")]
    [InlineData("v1.0-light")]
    public async Task ResolveAndFetch_FindBranchesAndBothKindsOfTag(string reference)
    {
        var repository = server.Create(_name, ("a.txt", "1"));
        var first = repository.Git("rev-parse", "HEAD");

        repository.Git("branch", "feature/one");
        repository.Git("tag", "-a", "v1.0", "-m", "annotated");
        repository.Git("tag", "v1.0-light");
        repository.Commit("second", ("a.txt", "2"));

        (await Reader.ResolveAsync(new GitSource(Url, reference), CancellationToken.None)).Commit.ShouldBe(first);

        using var fetched = await Reader.FetchAsync(new GitSource(Url, reference), 1, CancellationToken.None);

        fetched.Revision.Commit.ShouldBe(first);
        fetched.Revision.Reference.ShouldBe(reference);
    }

    [Fact]
    public async Task Resolve_ABranchAndATagOfOneName_TakesTheBranch()
    {
        var repository = server.Create(_name, ("a.txt", "1"));

        repository.Git("tag", "same");

        var second = repository.Commit("second", ("a.txt", "2"));

        repository.Git("branch", "same");

        (await Reader.ResolveAsync(new GitSource(Url, "same"), CancellationToken.None)).Commit.ShouldBe(second);
    }

    [Fact]
    public async Task Fetch_AFullCommit_TakesThatCommitAndNotTheTip()
    {
        var repository = server.Create(_name, ("a.txt", "1"));
        var first = repository.Git("rev-parse", "HEAD");

        repository.Commit("second", ("a.txt", "2"));

        using var fetched = await Reader.FetchAsync(new GitSource(Url, first), 1, CancellationToken.None);

        fetched.Revision.Commit.ShouldBe(first);
        (await fetched.RunAsync(["cat-file", "blob", $"{first}:a.txt"], 100, CancellationToken.None)).ShouldBe("1");
    }

    [Fact]
    public async Task Fetch_WithDepth_LetsACallerCompareCommits()
    {
        var repository = server.Create(_name, ("a.txt", "1"), ("b.txt", "1"));
        var first = repository.Git("rev-parse", "HEAD");
        var second = repository.Commit("second", ("b.txt", "2"));

        using var fetched = await Reader.FetchAsync(new GitSource(Url, "main"), 10, CancellationToken.None);

        (await fetched.RunAsync(["diff", "--name-only", first, second, "--"], 100, CancellationToken.None)).ShouldBe("b.txt\n");
    }

    [Theory]
    [InlineData("")]
    [InlineData("/")]
    public async Task AnAddressCopiedFromTheBrowser_IsReadAtItsCloneAddress(string suffix)
    {
        server.Create(_name, ("a.txt", "1"));

        using var fetched = await Reader.FetchAsync(new GitSource($"{server.Url}/{_name}{suffix}", "main"), 1, CancellationToken.None);

        fetched.Revision.Url.ShouldBe(Url);
    }

    [Fact]
    public async Task APrivateRepository_IsReadWithItsToken()
    {
        server.Create("private/" + _name, ("a.txt", "1"));

        var source = new GitSource($"{server.Url}/private/{_name}.git", "main", new GitCredential("oauth2", GitHttpsServer.Token));

        (await new GitSnapshotWriter(Reader, _setting).WriteAsync(source, Zip, CancellationToken.None)).FileCount.ShouldBe(1);
    }

    [Theory]
    [InlineData(null, GitSourceErrorKind.RepositoryNotFoundOrPrivate)]
    [InlineData("wrong", GitSourceErrorKind.CredentialRejected)]
    public async Task APrivateRepository_SaysWhetherTheAccountIsMissingOrRefused(string token, GitSourceErrorKind expected)
    {
        server.Create("private/" + _name, ("a.txt", "1"));

        var credential = token == null ? null : new GitCredential("oauth2", token);

        await ShouldFailAsync(new GitSource($"{server.Url}/private/{_name}.git", "main", credential), expected);
    }

    [Fact]
    public async Task ARepositoryThatDoesNotExist_SaysSo() => await ShouldFailAsync(new GitSource(Url, "main"), GitSourceErrorKind.RepositoryNotFoundOrPrivate);

    [Theory]
    [InlineData("missing")]
    [InlineData("0123456789012345678901234567890123456789")]
    public async Task AReferenceThatDoesNotExist_SaysSo(string reference)
    {
        server.Create(_name, ("a.txt", "1"));

        await ShouldFailAsync(new GitSource(Url, reference), GitSourceErrorKind.ReferenceNotFound);
    }

    [Fact]
    public async Task ALoopbackHost_IsRefusedUnlessTrusted()
    {
        server.Create(_name, ("a.txt", "1"));
        _setting.TrustedHosts.Clear();

        await ShouldFailAsync(new GitSource(Url, "main"), GitSourceErrorKind.AddressDenied);
    }

    [Theory]
    [InlineData("http://localhost/app.git", "main", GitSourceErrorKind.InvalidUrl)]
    [InlineData("https://localhost/app.git", "--upload-pack=x", GitSourceErrorKind.InvalidReference)]
    public async Task BadInput_IsRefusedBeforeGitRuns(string url, string reference, GitSourceErrorKind expected) => await ShouldFailAsync(new GitSource(url, reference), expected);

    [Fact]
    public async Task ACommandOverItsTime_TimesOut_AndACancelledOneIsCancelled()
    {
        server.Create(_name, ("a.txt", "1"));

        // A command that cannot be over before its time: one that is quick, such as "--version", sometimes was.
        var options = new GitProcessOptions(TimeSpan.FromMilliseconds(200));
        var asked = System.Diagnostics.Stopwatch.StartNew();

        (await Should.ThrowAsync<GitSourceException>(() => GitProcess.RunAsync(_output, ["-c", "alias.wait=!sleep 60", "wait"], options, CancellationToken.None))).Kind.ShouldBe(GitSourceErrorKind.TimedOut);
        asked.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(30), "the command is ended, not waited for");

        await Should.ThrowAsync<OperationCanceledException>(() => Reader.FetchAsync(new GitSource(Url, "main"), 1, new CancellationToken(true)));
    }

    [Fact]
    public async Task Snapshot_HoldsEveryFileAsCommitted_WhateverGitattributesSays()
    {
        var repository = server.Create(_name, (".gitattributes", "* text eol=crlf\nhidden.txt export-ignore\nversion.txt export-subst ident\n"), ("hidden.txt", "here"), ("version.txt", "$Format:%H$ $Id$"), ("run.sh", "#!/bin/sh\n"), ("src/資料.txt", "你好"));

        var snapshot = await new GitSnapshotWriter(Reader, _setting).WriteAsync(new GitSource(Url), Zip, CancellationToken.None);

        using var zip = ZipFile.OpenRead(Zip);

        zip.Entries.Where(e => e.Name.Length > 0).Select(e => e.FullName).ShouldBe([".gitattributes", "hidden.txt", "run.sh", "src/資料.txt", "version.txt"], ignoreOrder: true);
        (await ReadAsync(zip, "version.txt")).ShouldBe("$Format:%H$ $Id$");
        (await ReadAsync(zip, "run.sh")).ShouldBe("#!/bin/sh\n");
        (await ReadAsync(zip, "src/資料.txt")).ShouldBe("你好");
        snapshot.Revision.Commit.ShouldBe(repository.Git("rev-parse", "HEAD"));
        snapshot.FileCount.ShouldBe(5);
        snapshot.HasSubmodules.ShouldBeFalse();
        snapshot.UsesLfs.ShouldBeFalse();
    }

    [Fact]
    public async Task Snapshot_ThatFailsWhileWriting_LeavesNoZip()
    {
        var repository = server.Create(_name, ("a.txt", "1"));
        var blob = repository.Git("rev-parse", "HEAD:a.txt");

        File.WriteAllText(Path.Combine(_output, "tree"), $"100644 blob {blob}\t..\n");

        var tree = repository.GitWithInput(Path.Combine(_output, "tree"), "mktree");

        repository.Git("update-ref", "refs/heads/bad", repository.Git("commit-tree", tree, "-m", "bad"));

        await Should.ThrowAsync<GitSourceException>(() => new GitSnapshotWriter(Reader, _setting).WriteAsync(new GitSource(Url, "bad"), Zip, CancellationToken.None));

        File.Exists(Zip).ShouldBeFalse();
    }

    [Fact]
    public async Task Snapshot_ReportsSubmodulesAndLfsFiles()
    {
        var repository = server.Create(_name, ("logo.png", "version https://git-lfs.github.com/spec/v1\noid sha256:00\nsize 1\n"));

        repository.Git("update-index", "--add", "--cacheinfo", $"160000,{repository.Git("rev-parse", "HEAD")},library");
        repository.CommitIndex("submodule");

        var snapshot = await new GitSnapshotWriter(Reader, _setting).WriteAsync(new GitSource(Url), Zip, CancellationToken.None);

        snapshot.HasSubmodules.ShouldBeTrue();
        snapshot.UsesLfs.ShouldBeTrue();
        snapshot.FileCount.ShouldBe(1);
    }

    [Fact]
    public async Task Snapshot_OverTheFileLimit_IsRefusedAndWritesNothing()
    {
        server.Create(_name, ("a.txt", "1"), ("b.txt", "2"));
        _setting.MaxFiles = 1;

        await SnapshotShouldBeTooLargeAsync();
    }

    [Fact]
    public async Task Snapshot_ThatIsSmallToDownloadButLargeUnpacked_IsRefused()
    {
        server.Create(_name, ("zeros.txt", new string('0', 2 * 1024 * 1024)));
        _setting.MaxSizeMegabytes = 1;

        await SnapshotShouldBeTooLargeAsync();
    }

    [Fact]
    public async Task ADownloadOverTheSizeLimit_IsRefused()
    {
        var random = new byte[2 * 1024 * 1024];

        new Random(1).NextBytes(random);
        server.Create(_name, ("noise.txt", Convert.ToBase64String(random)));
        _setting.MaxSizeMegabytes = 1;

        await ShouldFailAsync(new GitSource(Url), GitSourceErrorKind.TooLarge);
    }

    [Fact]
    public async Task OutputOverItsLimit_IsRefused()
    {
        server.Create(_name, ("a.txt", new string('a', 1000)));

        using var fetched = await Reader.FetchAsync(new GitSource(Url), 1, CancellationToken.None);

        var failure = await Should.ThrowAsync<GitSourceException>(() => fetched.RunAsync(["cat-file", "blob", "FETCH_HEAD:a.txt"], 999, CancellationToken.None));

        failure.Kind.ShouldBe(GitSourceErrorKind.TooLarge);
        (await fetched.RunAsync(["cat-file", "blob", "FETCH_HEAD:a.txt"], 1000, CancellationToken.None)).Length.ShouldBe(1000);
    }

    [Fact]
    public async Task ADisposedRepository_LeavesNothingBehind()
    {
        server.Create(_name, ("a.txt", "1"));

        var fetched = await Reader.FetchAsync(new GitSource(Url), 1, CancellationToken.None);

        Directory.Exists(fetched.Directory).ShouldBeTrue();
        fetched.Dispose();
        Directory.Exists(fetched.Directory).ShouldBeFalse();
    }

    private async Task ShouldFailAsync(GitSource source, GitSourceErrorKind expected)
        => (await Should.ThrowAsync<GitSourceException>(async () => (await Reader.FetchAsync(source, 1, CancellationToken.None)).Dispose())).Kind.ShouldBe(expected);

    private async Task SnapshotShouldBeTooLargeAsync()
    {
        var failure = await Should.ThrowAsync<GitSourceException>(() => new GitSnapshotWriter(Reader, _setting).WriteAsync(new GitSource(Url), Zip, CancellationToken.None));

        failure.Kind.ShouldBe(GitSourceErrorKind.TooLarge);
        File.Exists(Zip).ShouldBeFalse();
    }

    private static async Task<string> ReadAsync(ZipArchive zip, string name)
    {
        using var reader = new StreamReader(zip.GetEntry(name)!.Open());

        return await reader.ReadToEndAsync();
    }
}
