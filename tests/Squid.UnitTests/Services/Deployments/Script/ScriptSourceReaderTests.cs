using System.Formats.Tar;
using System.IO;
using System.IO.Compression;
using System.Text;
using Microsoft.Extensions.Configuration;
using Moq;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DeploymentExecution.Exceptions;
using Squid.Core.Services.DeploymentExecution.Packages;
using Squid.Core.Services.DeploymentExecution.Script;
using Squid.Core.Services.Git;
using Squid.Core.Services.Git.Exceptions;
using Squid.Core.Settings.Git;
using Squid.Core.Settings.Scripts;
using Squid.Message.Enums;
using Squid.UnitTests.Services.Git;
using Xunit;

namespace Squid.UnitTests.Services.Deployments.Script;

[Collection(GitHttpsServerCollection.Name)]
public class ScriptSourceReaderTests(GitHttpsServer server)
{
    // ── Git: validation happens before any network call ──────────────────────

    [Theory]
    [InlineData(null, "main", "deploy.sh")]
    [InlineData("file:///tmp/repository", "main", "deploy.sh")]
    [InlineData("https://user:secret@example.com/repository", "main", "deploy.sh")]
    [InlineData("https://example.com/repository?secret=value", "main", "deploy.sh")]
    [InlineData("https://example.com/repository#fragment", "main", "deploy.sh")]
    [InlineData("https://example.com/repository", "--upload-pack=bad", "deploy.sh")]
    [InlineData("https://example.com/repository", "main:other", "deploy.sh")]
    [InlineData("https://example.com/repository", "main", "scripts/../deploy.sh")]
    [InlineData("https://example.com/repository", "main", "scripts:deploy.sh")]
    public async Task GitReader_RejectsUnsafeInputs(string url, string reference, string scriptPath)
    {
        var reader = new GitScriptSourceReader(new Mock<IGitRemoteReader>(MockBehavior.Strict).Object);

        await Assert.ThrowsAsync<DeploymentValidationException>(
            () => reader.ReadAsync(url, reference, scriptPath, CancellationToken.None));
    }

    [Fact]
    public async Task GitReader_UsesTheSharedModuleToReadTheScriptAtATag()
    {
        var name = $"run-script-{Guid.NewGuid():N}";
        var repository = server.Create(name, ("scripts/deploy.ps1", "\uFEFFecho tagged"));
        repository.Git("tag", "v1.0");
        repository.Commit("change the script", ("scripts/deploy.ps1", "echo main"));
        var reader = new GitScriptSourceReader(new GitRemoteReader(new GitSourceSetting { TrustedHosts = ["localhost"] }));
        var url = $"{server.Url}/{name}.git";

        var tagged = await reader.ReadAsync(url, "v1.0", "scripts/deploy.ps1", CancellationToken.None);
        var main = await reader.ReadAsync(url, "main", "scripts/deploy.ps1", CancellationToken.None);
        Assert.Equal("echo tagged", tagged.Body);
        Assert.Equal("echo main", main.Body);
        Assert.True(GitNames.IsCommit(tagged.Commit));
        Assert.True(GitNames.IsCommit(main.Commit));
        Assert.NotEqual(tagged.Commit, main.Commit);
    }

    [Theory]
    [InlineData(1200)] // UTF-16 LE
    [InlineData(1201)] // UTF-16 BE
    [InlineData(12000)] // UTF-32 LE
    public async Task GitReader_PreservesTheEncodingOfScriptsWithALegacyBom(int codePage)
    {
        const string script = "Write-Output 'déploiement 完成'\n";
        var name = $"run-script-encoding-{Guid.NewGuid():N}";
        var repository = server.Create(name, ("deploy.ps1", ""));
        var scriptPath = Path.Combine(server.Root, $"{name}.git", "deploy.ps1");
        await File.WriteAllTextAsync(scriptPath, script, Encoding.GetEncoding(codePage));
        repository.Git("add", "--", "deploy.ps1");
        repository.CommitIndex("Store the script with a byte order mark");
        var reader = new GitScriptSourceReader(new GitRemoteReader(new GitSourceSetting { TrustedHosts = ["localhost"] }));

        var text = await reader.ReadAsync($"{server.Url}/{name}.git", "main", "deploy.ps1", CancellationToken.None);

        Assert.Equal(script, text.Body);
    }

    [Fact]
    public async Task GitReader_ReportsMissingFilesAndRejectsFilesOverTheScriptLimit()
    {
        var name = $"run-script-limits-{Guid.NewGuid():N}";
        server.Create(name, ("large.sh", new string('x', 1024 * 1024 + 1)));
        var reader = new GitScriptSourceReader(new GitRemoteReader(new GitSourceSetting { TrustedHosts = ["localhost"] }));
        var url = $"{server.Url}/{name}.git";

        var missing = await Assert.ThrowsAsync<DeploymentValidationException>(() => reader.ReadAsync(url, "main", "missing.sh", CancellationToken.None));
        var oversized = await Assert.ThrowsAsync<DeploymentValidationException>(() => reader.ReadAsync(url, "main", "large.sh", CancellationToken.None));

        Assert.Contains("was not found", missing.Message);
        Assert.Contains("1048576 byte limit", oversized.Message);
    }

    [Fact]
    public async Task GitReader_PreservesTheSharedReadersSafeError()
    {
        const string url = "https://example.com/repo.git";
        var error = new GitSourceException(GitSourceErrorKind.ReferenceNotFound);
        var sharedReader = new Mock<IGitRemoteReader>(MockBehavior.Strict);
        sharedReader.Setup(reader => reader.FetchAsync(new GitSource(url, "missing", null), 1, It.IsAny<CancellationToken>())).ThrowsAsync(error);
        var reader = new GitScriptSourceReader(sharedReader.Object);

        var exception = await Assert.ThrowsAsync<DeploymentValidationException>(() => reader.ReadAsync(url, "missing", "deploy.sh", CancellationToken.None));

        Assert.Equal(error.Message, exception.Message);
    }

    [Fact]
    public async Task GitReader_CancelledWaiterDoesNotCancelTheSharedFetchAndFailedFetchCanRetry()
    {
        const string url = "https://git.example.test/repository";
        var firstFetch = new TaskCompletionSource<GitScript>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var reader = new GitScriptSourceReader((_, _, _) => Interlocked.Increment(ref calls) == 1
            ? firstFetch.Task : Task.FromResult(new GitScript("echo retry", new string('a', 40))));
        using var cancellation = new CancellationTokenSource();

        var cancelledWaiter = reader.ReadAsync(url, "main", "deploy.sh", cancellation.Token);
        var otherWaiter = reader.ReadAsync(url, "main", "deploy.sh", CancellationToken.None);
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelledWaiter);
        Assert.False(otherWaiter.IsCompleted);
        Assert.Equal(1, calls);

        firstFetch.SetException(new DeploymentValidationException("Fetch failed."));
        await Assert.ThrowsAsync<DeploymentValidationException>(() => otherWaiter);

        Assert.Equal("echo retry", (await reader.ReadAsync(url, "main", "deploy.sh", CancellationToken.None)).Body);
        Assert.Equal(2, calls);
    }

    // ── Package: reads a file out of the acquired zip ────────────────────────

    [Fact]
    public void PackageReader_NormalizesBackslashesAndLeadingSlash()
    {
        var package = CreatePackage(("scripts/deploy.sh", "echo normalized"));
        try
        {
            var content = new PackageScriptSourceReader().Read(package, "\\scripts\\deploy.sh");

            Assert.Equal("echo normalized", content);
        }
        finally { File.Delete(package); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PackageReader_ReadsRelativeScriptFromTar(bool compressed)
    {
        var package = Path.GetTempFileName();
        try
        {
            using (var file = File.Create(package))
            using (var tar = new TarWriter(compressed ? new GZipStream(file, CompressionMode.Compress) : file))
            using (var script = new MemoryStream(Encoding.UTF8.GetBytes("echo from-tar")))
            {
                tar.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "./scripts/deploy.sh") { DataStream = script });
            }

            Assert.Equal("echo from-tar", new PackageScriptSourceReader().Read(package, "scripts/deploy.sh"));
        }
        finally { File.Delete(package); }
    }

    [Fact]
    public async Task TarScanLimit_AppliesToSkippedEntriesDuringAcquisitionAndReading()
    {
        var package = CreateCompressedTarPackage([("data.txt", new string('a', 1024 * 1024)), ("deploy.sh", "echo ready")]);

        try
        {
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string>
            {
                ["RunScript:TarMaxScanMiB"] = "1"
            }).Build();
            var setting = new RunScriptSetting(configuration);
            var feed = new ExternalFeed { Id = 1, FeedType = "Generic" };
            var fetcher = new Mock<IPackageContentFetcher>();
            fetcher.Setup(f => f.FetchArchiveAsync(feed, "scripts", "1.0.0", CancellationToken.None))
                .ReturnsAsync(new PackageFetchResult([], [], File.ReadAllBytes(package)));
            var acquisition = new PackageAcquisitionService(fetcher.Object, runScriptSetting: setting);

            var acquisitionError = await Assert.ThrowsAsync<DeploymentValidationException>(() => acquisition.AcquireScriptPackageAsync(feed, "scripts", "1.0.0", 1, CancellationToken.None));
            var readError = Assert.Throws<DeploymentValidationException>(() => new PackageScriptSourceReader(setting).Read(package, "deploy.sh"));

            Assert.Contains("1 MiB scan limit", acquisitionError.Message);
            Assert.Contains("RunScript:TarMaxScanMiB", acquisitionError.Message);
            Assert.Equal(acquisitionError.Message, readError.Message);
            Assert.Equal("echo ready", new PackageScriptSourceReader().Read(package, "deploy.sh"));
        }
        finally { File.Delete(package); }
    }

    [Fact]
    public void PackageReader_RejectsScriptLargerThanTheTextLimit()
    {
        var package = CreatePackage(("deploy.sh", new string('a', 1024 * 1024 + 1)));
        try
        {
            var exception = Assert.Throws<DeploymentValidationException>(
                () => new PackageScriptSourceReader().Read(package, "deploy.sh"));
            Assert.Contains("byte limit", exception.Message);
        }
        finally { File.Delete(package); }
    }

    [Fact]
    public void PackageReader_MissingEntry_Throws()
    {
        var package = CreatePackage(("scripts/deploy.sh", "echo"));
        try
        {
            var exception = Assert.Throws<DeploymentValidationException>(
                () => new PackageScriptSourceReader().Read(package, "scripts/missing.sh"));

            Assert.Contains("scripts/missing.sh", exception.Message);
        }
        finally { File.Delete(package); }
    }

    [Fact]
    public void PackageReader_MissingFile_Throws()
    {
        Assert.Throws<DeploymentValidationException>(
            () => new PackageScriptSourceReader().Read("/tmp/does-not-exist-squid.zip", "deploy.sh"));
    }

    [Fact]
    public void PackageReader_EmptyZip_ReportsTheMissingScript()
    {
        var package = Path.Combine(Path.GetTempPath(), $"squid-empty-package-{Guid.NewGuid():N}.zip");
        File.WriteAllBytes(package, [0x50, 0x4B, 0x05, 0x06, .. new byte[18]]);
        try
        {
            var error = Assert.Throws<DeploymentValidationException>(
                () => new PackageScriptSourceReader().Read(package, "deploy.sh"));

            Assert.Contains("was not found", error.Message);
        }
        finally { File.Delete(package); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PackageReader_PrefersExactCaseAndRejectsAnAmbiguousFallback(bool compressedTar)
    {
        (string Path, string Content)[] entries =
        [
            ("scripts/Deploy.sh", new string('a', 1024 * 1024 + 1)),
            ("scripts/dePloy.sh", "echo alternate"),
            ("scripts/deploy.sh", "echo exact")
        ];
        var package = compressedTar ? CreateCompressedTarPackage(entries) : CreatePackage(entries);
        try
        {
            var reader = new PackageScriptSourceReader();
            Assert.Equal("echo exact", reader.Read(package, "/scripts/deploy.sh"));
            var error = Assert.Throws<DeploymentValidationException>(() => reader.Read(package, "scripts/DEPLOY.sh"));
            Assert.Contains("More than one script", error.Message);
        }
        finally { File.Delete(package); }
    }

    private static string CreateCompressedTarPackage((string Path, string Content)[] entries)
    {
        var path = Path.GetTempFileName();
        using var file = File.Create(path);
        using var tar = new TarWriter(new GZipStream(file, CompressionMode.Compress));
        foreach (var (name, content) in entries)
        {
            using var data = new MemoryStream(Encoding.UTF8.GetBytes(content));
            tar.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, name) { DataStream = data });
        }
        return path;
    }

    private static string CreatePackage(params (string Path, string Content)[] entries)
    {
        var path = Path.Combine(Path.GetTempPath(), $"squid-script-package-{Guid.NewGuid():N}.zip");

        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);

        foreach (var (entryPath, content) in entries)
        {
            using var writer = new StreamWriter(archive.CreateEntry(entryPath).Open(), Encoding.UTF8);

            writer.Write(content);
        }

        return path;
    }
}
