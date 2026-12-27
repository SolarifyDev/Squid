using System.IO;
using System.IO.Compression;
using System.Linq;
using Squid.Core.Services.Git;
using Squid.Core.Services.Git.Exceptions;
using Squid.Core.Settings.Git;
using Squid.Message.Enums;
using Squid.Message.Models.Git;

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

        (await new GitSnapshotWriter(Reader, _setting).WriteAsync(new GitLocation(source), Zip, CancellationToken.None)).FileCount.ShouldBe(1);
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

        var snapshot = await new GitSnapshotWriter(Reader, _setting).WriteAsync(new GitLocation(new GitSource(Url)), Zip, CancellationToken.None);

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
    public async Task Snapshot_OfAFolder_HoldsThatFolderAlone_FromItsOwnRoot()
    {
        server.Create(_name, ("root.txt", "1"), ("apps/web/Dockerfile", "FROM x"), ("apps/web/src/資料 1.txt", "2"), ("apps/web-old/a.txt", "3"));

        var snapshot = await WriteAsync("apps/web");

        Entries().ShouldBe(["Dockerfile", "src/資料 1.txt"], ignoreOrder: true);
        snapshot.FileCount.ShouldBe(2);
        snapshot.ContentBytes.ShouldBe(7);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("root.txt")]
    [InlineData("Apps")]
    [InlineData("apps/../apps")]
    [InlineData("/apps")]
    [InlineData("--help")]
    public async Task Snapshot_OfAFolderThatIsNotThere_SaysSo(string folder)
    {
        server.Create(_name, ("root.txt", "1"), ("apps/a.txt", "2"));

        (await Should.ThrowAsync<GitSourceException>(() => WriteAsync(folder))).Kind.ShouldBe(GitSourceErrorKind.FolderNotFound);
        File.Exists(Zip).ShouldBeFalse();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("web")]
    public async Task Snapshot_LeavesOutWhatLooksLikeASecret_AndNamesIt(string folder)
    {
        var prefix = folder == null ? "" : folder + "/";
        string[] secrets = [".ENV", ".env.local", "deep/.npmrc", "deep/.ssh/config", "deep/tls.key", "[a]*.pem", "a\"b\\c.pem", "-x.key", ":(top)y.key"];
        string[] kept = [".env.example", "a.txt", "deep/keys.txt", "x.key/readme.txt", "a.pem.txt"];

        server.Create(_name, secrets.Concat(kept).Select(path => (prefix + path, "text")).ToArray());

        var snapshot = await WriteAsync(folder);

        Entries().ShouldBe(kept.Select(path => (folder == null ? prefix : "") + path), ignoreOrder: true);
        snapshot.LeftOut.ShouldBe(secrets, ignoreOrder: true);
        snapshot.FileCount.ShouldBe(kept.Length);
        snapshot.ContentBytes.ShouldBe(kept.Length * 4);
    }

    [Theory]
    [InlineData(".aws")]
    [InlineData("deep/.ssh/more")]
    public async Task Snapshot_OfAFolderThatHoldsSecrets_LeavesThemOut(string folder)
    {
        server.Create(_name, ("a.txt", "1"), (folder + "/config", "2"), (folder + "/below/credentials", "3"));

        var snapshot = await WriteAsync(folder);

        Entries().ShouldBeEmpty();
        snapshot.LeftOut.ShouldBe(["config", "below/credentials"], ignoreOrder: true);
    }

    // With the real unzip, as a server unpacks it. The Mac's own refuses such links by itself, the one on Linux makes them.
    [Theory]
    [InlineData(null, 34)]
    [InlineData("web", 33)]
    public async Task Snapshot_LeavesOutALinkThatLeadsOut_AndNamesIt(string folder, int contentBytes)
    {
        if (OperatingSystem.IsWindows()) return;

        var prefix = folder == null ? "" : folder + "/";
        (string Path, string Target)[] leadingOut = [("up", "../outside.txt"), ("absolute", "/etc/hostname"), ("site", "/srv"), ("deep/up", "../../outside.txt"), ("deep/linked/outside", "../../..")];
        (string Path, string Target)[] kept = [("near", "a.txt"), ("deep/near", "../a.txt"), ("folder", "deep"), ("missing", "gone.txt")];

        server.Create(_name, ("outside.txt", "x"), (prefix + "a.txt", "text"), (prefix + "deep/b.txt", "text"));
        server.Open(_name).CommitLinks(leadingOut.Concat(kept).Select(l => (prefix + l.Path, l.Target)).ToArray());

        var snapshot = await WriteAsync(folder);
        var unpacked = Unzip();

        snapshot.LinksLeftOut.ShouldBe(leadingOut.Select(l => prefix + l.Path).Select(p => folder == null ? p : p[prefix.Length..]), ignoreOrder: true);
        snapshot.LeftOut.ShouldBeEmpty();
        snapshot.FileCount.ShouldBe(Entries().Count);
        snapshot.ContentBytes.ShouldBe(contentBytes);

        foreach (var (path, target) in kept) new FileInfo(Path.Combine(unpacked.FullName, folder == null ? prefix + path : path)).LinkTarget.ShouldBe(target);
    }

    // On a Mac "Up/out" is unpacked through the link "up", to the top, and leads out of it.
    [Fact]
    public async Task Snapshot_LeavesOutALinkThatIsAFolderInAnotherCase()
    {
        var repository = server.Create(_name, ("a.txt", "text"));
        var up = LinkTo(repository, ".");
        var folder = repository.GitWithInput(Written($"120000 blob {LinkTo(repository, "..")}\tout\n"), "mktree");

        CommitTree(repository, $"100644 blob {repository.Git("rev-parse", "HEAD:a.txt")}\ta.txt\n040000 tree {folder}\tUp\n120000 blob {up}\tup\n");

        (await WriteAsync(null)).LinksLeftOut.ShouldBe(["up"]);
        Entries().ShouldContain("Up/out");
    }

    // No Git makes a link and a folder of one name, but git archive packs them: "x/y" leads to the top, and "x/y/out" from there out of it, though by its path it would not.
    [Fact]
    public async Task Snapshot_OfATreeWithALinkAndAFolderOfOneName_IsRefused()
    {
        var repository = server.Create(_name, ("a.txt", "text"));
        var folder = repository.GitWithInput(Written($"120000 blob {LinkTo(repository, "../..")}\tout\n"), "mktree");
        var both = repository.GitWithInput(Written($"120000 blob {LinkTo(repository, "..")}\ty\n040000 tree {folder}\ty\n"), "mktree");

        CommitTree(repository, $"040000 tree {both}\tx\n");

        (await Should.ThrowAsync<GitSourceException>(() => WriteAsync(null))).Kind.ShouldBe(GitSourceErrorKind.Failed);
    }

    // The byte FF is no text, so it is read as the sign for "unreadable", which is a name of its own: whoever asks for one of the two by its text gets the other.
    [Theory]
    [InlineData("120000", "120000", "")]
    [InlineData("100644", "120000", "")]
    [InlineData("100644", "100644", ".pem")]
    [InlineData("120000", "100644", ".pem")]
    public async Task Snapshot_OfATreeWithTwoNamesThatReadTheSame_IsRefused(string modeOfTheReadable, string modeOfTheOther, string ending)
    {
        var repository = server.Create(_name, ("a.txt", "text"));
        var content = LinkTo(repository, "/etc/hostname");

        CommitTree(repository, $"{modeOfTheReadable} blob {content}\tbad\u00EF\u00BF\u00BDname{ending}\n{modeOfTheOther} blob {content}\tbad\u00FFname{ending}\n");

        (await Should.ThrowAsync<GitSourceException>(() => WriteAsync(null))).Kind.ShouldBe(GitSourceErrorKind.Failed);
        File.Exists(Zip).ShouldBeFalse();
    }

    private string LinkTo(TestRepository repository, string target) => repository.GitWithInput(Written(target), "hash-object", "-w", "--stdin");

    private void CommitTree(TestRepository repository, string tree) => repository.Git("update-ref", "refs/heads/main", repository.Git("commit-tree", repository.GitWithInput(Written(tree), "mktree"), "-m", "made by hand"));

    // Every character is one byte, so that a name can be written that is no text.
    private string Written(string text)
    {
        var file = Path.Combine(_output, "input");

        File.WriteAllText(file, text, System.Text.Encoding.Latin1);

        return file;
    }

    // A build or a site is taken from the folder that was named: a link of that name would lead the server that unpacks it elsewhere.
    [Theory]
    [InlineData("/srv")]
    [InlineData("../real")]
    public async Task Snapshot_OfAFolderThatIsALink_IsRefused_WhereverItLeads(string target)
    {
        if (OperatingSystem.IsWindows()) return;

        server.Create(_name, ("real/a.txt", "text"));
        server.Open(_name).CommitLinks(("apps/web", target));

        (await Should.ThrowAsync<GitSourceException>(() => WriteAsync("apps/web"))).Kind.ShouldBe(GitSourceErrorKind.FolderNotFound);
    }

    private DirectoryInfo Unzip()
    {
        var directory = Directory.CreateDirectory(Path.Combine(_output, "unpacked"));

        using var unzip = System.Diagnostics.Process.Start("unzip", ["-q", "-o", Zip, "-d", directory.FullName]);

        unzip.WaitForExit(TimeSpan.FromSeconds(30)).ShouldBeTrue("unzip did not end within 30 seconds");
        unzip.ExitCode.ShouldBe(0);

        return directory;
    }

    // A zip holds times in steps of two seconds, so the second one is written in another step.
    [Theory]
    [InlineData(false, null)]
    [InlineData(true, null)]
    [InlineData(false, "web")]
    [InlineData(true, "web")]
    public async Task Snapshot_OfOneCommit_IsTheSameToTheByte_AndCarriesTheTimeOfTheCommit(bool hasSecret, string folder)
    {
        var repository = server.Create(_name, ("a.txt", "1"), ("web/a.txt", "2"), (hasSecret ? "web/.env" : "web/b.txt", "3"));
        var committed = DateTimeOffset.FromUnixTimeSeconds(long.Parse(repository.Git("log", "-1", "--format=%ct"))).UtcDateTime;

        await WriteAsync(folder);

        var first = await File.ReadAllBytesAsync(Zip);

        await Task.Delay(TimeSpan.FromSeconds(2.1));
        await WriteAsync(folder);

        (await File.ReadAllBytesAsync(Zip)).ShouldBe(first);

        using var zip = ZipFile.OpenRead(Zip);

        zip.Entries.ShouldAllBe(e => (committed - e.LastWriteTime.DateTime).Duration() < TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task Snapshot_LeavingSecretsOut_KeepsScriptsRunnableAndIgnoresGitattributesAllTheSame()
    {
        server.Create(_name, (".env", "x"), (".gitattributes", "hidden.txt export-ignore\n"), ("hidden.txt", "here"), ("run.sh", "#!/bin/sh\n")).Git("update-index", "--chmod=+x", "run.sh");

        server.Open(_name).CommitIndex("runnable");

        await WriteAsync(null);

        Entries().ShouldBe([".gitattributes", "hidden.txt", "run.sh"], ignoreOrder: true);

        using var zip = ZipFile.OpenRead(Zip);

        ((zip.GetEntry("run.sh")!.ExternalAttributes >> 16) & 0b001_000_000).ShouldNotBe(0);
    }

    [Theory]
    [InlineData("main", null, null)]
    [InlineData("feature/one", null, null)]
    [InlineData("feature/one", "apps/web", null)]
    [InlineData("v1.0", "apps/web", null)]
    [InlineData("HEAD-COMMIT", "apps/web", null)]
    [InlineData("missing/branch", "apps", GitSourceErrorKind.ReferenceNotFound)]
    [InlineData("missing", ".github", GitSourceErrorKind.ReferenceNotFound)]
    [InlineData("missing", "my%20folder", GitSourceErrorKind.ReferenceNotFound)]
    public async Task APageAddress_IsSplitIntoReferenceAndFolder_ByWhatTheRepositoryHas(string reference, string folder, GitSourceErrorKind? expected)
    {
        var repository = server.Create(_name, ("apps/web/a.txt", "1"));

        repository.Git("branch", "feature/one");
        repository.Git("tag", "v1.0");
        reference = reference.Replace("HEAD-COMMIT", repository.Git("rev-parse", "HEAD"));

        var pasted = new GitSource($"{server.Url}/{_name}/-/tree/{reference}/{folder}") { PublicOnly = true };
        var locating = () => new GitSourceLocator(Reader).LocateAsync(pasted, CancellationToken.None);

        if (expected != null)
        {
            (await Should.ThrowAsync<GitSourceException>(locating)).Kind.ShouldBe(expected.Value);
            return;
        }

        var location = await locating();

        location.ShouldBe(new GitLocation(new GitSource($"{server.Url}/{_name}", reference) { PublicOnly = true }, folder));
        (await new GitSnapshotWriter(Reader, _setting).WriteAsync(location, Zip, CancellationToken.None)).FileCount.ShouldBe(1);
    }

    [Fact]
    public async Task AnAddressWithoutAPage_MeansTheDefaultBranch_AndLosesItsPassword()
    {
        var location = await new GitSourceLocator(Reader).LocateAsync(new GitSource(Url.Replace("https://", "https://amy:secret@")), CancellationToken.None);

        location.ShouldBe(new GitLocation(new GitSource(Url)));
    }

    [Fact]
    public async Task AVeryLongPage_AsksTheHostOnlyAFewTimes()
    {
        var reader = new Mock<IGitRemoteReader>();

        reader.Setup(r => r.ResolveAsync(It.IsAny<GitSource>(), It.IsAny<CancellationToken>())).ThrowsAsync(new GitSourceException(GitSourceErrorKind.ReferenceNotFound));

        await Should.ThrowAsync<GitSourceException>(() => new GitSourceLocator(reader.Object).LocateAsync(new GitSource("https://github.com/a/b/tree/" + string.Join('/', Enumerable.Repeat("x", 200))), CancellationToken.None));

        reader.Verify(r => r.ResolveAsync(It.IsAny<GitSource>(), It.IsAny<CancellationToken>()), Times.Exactly(8));
    }

    [Fact]
    public async Task AFailureThatIsNotAMissingName_IsSaidAtOnce()
        => (await Should.ThrowAsync<GitSourceException>(() => new GitSourceLocator(Reader).LocateAsync(new GitSource($"{server.Url}/private/{_name}/-/tree/main/a"), CancellationToken.None))).Kind.ShouldBe(GitSourceErrorKind.RepositoryNotFoundOrPrivate);

    // Without the flag the same address gets another refusal, so this shows that the flag arrives where the connection is made.
    [Theory]
    [InlineData(true, GitSourceErrorKind.HostNotPublic)]
    [InlineData(false, GitSourceErrorKind.AddressDenied)]
    public async Task PublicOnly_IsAskedForEveryConnection(bool publicOnly, GitSourceErrorKind expected)
    {
        var reader = new GitRemoteReader(new GitSourceSetting());
        var source = new GitSource("https://127.0.0.1/a/b") { PublicOnly = publicOnly };

        (await Should.ThrowAsync<GitSourceException>(() => reader.ResolveAsync(source, CancellationToken.None))).Kind.ShouldBe(expected);
        (await Should.ThrowAsync<GitSourceException>(() => reader.FetchAsync(source, 1, CancellationToken.None))).Kind.ShouldBe(expected);
    }

    private Task<GitSnapshot> WriteAsync(string folder) => new GitSnapshotWriter(Reader, _setting).WriteAsync(new GitLocation(new GitSource(Url), folder), Zip, CancellationToken.None);

    private List<string> Entries()
    {
        using var zip = ZipFile.OpenRead(Zip);

        return zip.Entries.Where(e => e.Name.Length > 0).Select(e => e.FullName).ToList();
    }

    [Fact]
    public async Task Snapshot_ThatFailsWhileWriting_LeavesNoZip()
    {
        var repository = server.Create(_name, ("a.txt", "1"));
        var blob = repository.Git("rev-parse", "HEAD:a.txt");

        File.WriteAllText(Path.Combine(_output, "tree"), $"100644 blob {blob}\t..\n");

        var tree = repository.GitWithInput(Path.Combine(_output, "tree"), "mktree");

        repository.Git("update-ref", "refs/heads/bad", repository.Git("commit-tree", tree, "-m", "bad"));

        await Should.ThrowAsync<GitSourceException>(() => new GitSnapshotWriter(Reader, _setting).WriteAsync(new GitLocation(new GitSource(Url, "bad")), Zip, CancellationToken.None));

        File.Exists(Zip).ShouldBeFalse();
    }

    [Fact]
    public async Task Snapshot_ReportsSubmodulesAndLfsFiles()
    {
        var repository = server.Create(_name, ("logo.png", "version https://git-lfs.github.com/spec/v1\noid sha256:00\nsize 1\n"));

        repository.Git("update-index", "--add", "--cacheinfo", $"160000,{repository.Git("rev-parse", "HEAD")},library");
        repository.CommitIndex("submodule");

        var snapshot = await new GitSnapshotWriter(Reader, _setting).WriteAsync(new GitLocation(new GitSource(Url)), Zip, CancellationToken.None);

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
        var failure = await Should.ThrowAsync<GitSourceException>(() => new GitSnapshotWriter(Reader, _setting).WriteAsync(new GitLocation(new GitSource(Url)), Zip, CancellationToken.None));

        failure.Kind.ShouldBe(GitSourceErrorKind.TooLarge);
        File.Exists(Zip).ShouldBeFalse();
    }

    private static async Task<string> ReadAsync(ZipArchive zip, string name)
    {
        using var reader = new StreamReader(zip.GetEntry(name)!.Open());

        return await reader.ReadToEndAsync();
    }
}
