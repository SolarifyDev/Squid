using System.Formats.Tar;
using System.IO;
using System.IO.Compression;
using System.Text;
using Squid.Core.Services.DeploymentExecution.Exceptions;
using Squid.Core.Services.DeploymentExecution.Script;
using Xunit;

namespace Squid.UnitTests.Services.Deployments.Script;

public class ScriptSourceReaderTests
{
    // ── Git: validation happens before any network call ──────────────────────

    [Theory]
    [InlineData(null, "main", "deploy.sh")]
    [InlineData("file:///tmp/repository", "main", "deploy.sh")]
    [InlineData("http://example.com/repository", "main", "deploy.sh")]
    [InlineData("https://user:secret@example.com/repository", "main", "deploy.sh")]
    [InlineData("https://example.com/repository?secret=value", "main", "deploy.sh")]
    [InlineData("https://example.com/repository#fragment", "main", "deploy.sh")]
    [InlineData("https://example.com/repository", "--upload-pack=bad", "deploy.sh")]
    [InlineData("https://example.com/repository", "main:other", "deploy.sh")]
    [InlineData("https://example.com/repository", "main", "scripts/../deploy.sh")]
    [InlineData("https://example.com/repository", "main", "scripts:deploy.sh")]
    public async Task GitReader_RejectsUnsafeInputs(string url, string reference, string scriptPath)
    {
        var reader = new GitScriptSourceReader();

        await Assert.ThrowsAsync<DeploymentValidationException>(
            () => reader.ReadAsync(url, reference, scriptPath, CancellationToken.None));
    }

    // ── Package: reads a file out of the acquired zip ────────────────────────

    [Fact]
    public void PackageReader_ReadsFileFromArchive()
    {
        var package = CreatePackage(("scripts/deploy.sh", "echo from-package"));
        try
        {
            var content = new PackageScriptSourceReader().Read(package, "scripts/deploy.sh");

            Assert.Equal("echo from-package", content);
        }
        finally { File.Delete(package); }
    }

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

    [Theory]
    [InlineData("zip")]
    [InlineData("tar")]
    [InlineData("tar.gz")]
    public void PackageReader_PrefersExactCaseAndRejectsAnAmbiguousFallback(string format)
    {
        var package = format == "zip"
            ? CreatePackage(("scripts/Deploy.sh", "echo upper"), ("scripts/deploy.sh", "echo exact"))
            : CreateTarPackage(format == "tar.gz");
        try
        {
            var reader = new PackageScriptSourceReader();
            Assert.Equal("echo exact", reader.Read(package, "/scripts/deploy.sh"));
            var error = Assert.Throws<DeploymentValidationException>(() => reader.Read(package, "scripts/DEPLOY.sh"));
            Assert.Contains("More than one script", error.Message);
        }
        finally { File.Delete(package); }
    }

    private static string CreateTarPackage(bool compressed)
    {
        var path = Path.GetTempFileName();
        using var file = File.Create(path);
        using var tar = new TarWriter(compressed ? new GZipStream(file, CompressionMode.Compress) : file);
        using var upper = new MemoryStream(Encoding.UTF8.GetBytes("echo upper"));
        using var exact = new MemoryStream(Encoding.UTF8.GetBytes("echo exact"));
        tar.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "scripts/Deploy.sh") { DataStream = upper });
        tar.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "scripts/deploy.sh") { DataStream = exact });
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
