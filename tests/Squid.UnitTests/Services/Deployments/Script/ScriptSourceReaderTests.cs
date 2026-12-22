using System.Formats.Tar;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Text;
using Microsoft.Extensions.Configuration;
using Moq;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DeploymentExecution.Exceptions;
using Squid.Core.Services.DeploymentExecution.Packages;
using Squid.Core.Services.DeploymentExecution.Script;
using Squid.Core.Services.Git;
using Squid.Core.Settings.Scripts;
using Xunit;

namespace Squid.UnitTests.Services.Deployments.Script;

public class ScriptSourceReaderTests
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
    [InlineData("https://127.0.0.1:8443/repository", "main", "deploy.sh")]
    [InlineData("https://[::1]/repository", "main", "deploy.sh")]
    [InlineData("https://169.254.169.254/latest/meta-data", "main", "deploy.sh")]
    public async Task GitReader_RejectsUnsafeInputs(string url, string reference, string scriptPath)
    {
        var reader = new GitScriptSourceReader();

        await Assert.ThrowsAsync<DeploymentValidationException>(
            () => reader.ReadAsync(url, reference, scriptPath, CancellationToken.None));
    }

    // ── Git: loopback and metadata hosts need an explicit operator override ───

    [Theory]
    [InlineData("https://127.0.0.1/repository")]
    [InlineData("https://[::1]/repository")]
    [InlineData("https://169.254.169.254/latest/meta-data")]
    [InlineData("https://[fe80::1]/repository")]
    public void GitRepositoryUrl_RejectsLoopbackAndLinkLocalHosts(string url)
    {
        Assert.False(GitProcess.IsHttpsRepositoryUrl(url, new GitRepositoryOptions()));
    }

    [Theory]
    [InlineData("https://example.com/repository")]
    [InlineData("https://git.internal.example:8443/repository")]
    public void GitRepositoryUrl_AcceptsPublicHttpsHosts(string url)
    {
        Assert.True(GitProcess.IsHttpsRepositoryUrl(url, new GitRepositoryOptions()));
    }

    [Fact]
    public void GitRepositoryUrl_AllowsAnExplicitlyAllowedLoopbackHost()
    {
        var options = new GitRepositoryOptions { AllowedHosts = ["127.0.0.1"] };

        Assert.True(GitProcess.IsHttpsRepositoryUrl("https://127.0.0.1/repository", options));
        Assert.False(GitProcess.IsHttpsRepositoryUrl("https://127.0.0.2/repository", options));
    }

    [Fact]
    public void GitRepositoryUrl_AllowsLoopbackEverywhereWhenConfigured()
    {
        Assert.True(GitProcess.IsHttpsRepositoryUrl("https://[::1]/repository", new GitRepositoryOptions { AllowLoopback = true }));
    }

    [Fact]
    public void GitRepository_UsesTheOriginalHostAndPortWithValidatedAddresses()
    {
        var repository = new Uri("https://git.example.test:8443/repository");

        var resolve = GitProcess.CurlResolveEntry(repository, [IPAddress.Parse("192.0.2.10"), IPAddress.Parse("2001:db8::10")]);

        Assert.Equal("git.example.test:8443:192.0.2.10,[2001:db8::10]", resolve);
    }

    [Fact]
    public async Task GitReader_CancelledWaiterDoesNotCancelTheSharedFetchAndFailedFetchCanRetry()
    {
        const string url = "https://git.example.test/repository";
        var firstFetch = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var reader = new GitScriptSourceReader((_, _, _) => Interlocked.Increment(ref calls) == 1
            ? firstFetch.Task : Task.FromResult("echo retry"));
        using var cancellation = new CancellationTokenSource();

        var cancelledWaiter = reader.ReadAsync(url, "main", "deploy.sh", cancellation.Token);
        var otherWaiter = reader.ReadAsync(url, "main", "deploy.sh", CancellationToken.None);
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelledWaiter);
        Assert.False(otherWaiter.IsCompleted);
        Assert.Equal(1, calls);

        firstFetch.SetException(new DeploymentValidationException("Fetch failed."));
        await Assert.ThrowsAsync<DeploymentValidationException>(() => otherWaiter);

        Assert.Equal("echo retry", await reader.ReadAsync(url, "main", "deploy.sh", CancellationToken.None));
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
