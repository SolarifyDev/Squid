using System.IO;
using System.IO.Compression;
using System.Text;
using System.Formats.Tar;
using Microsoft.Extensions.Configuration;
using Squid.Core.Services.DeploymentExecution.Packages;
using Squid.Core.Settings.Scripts;

namespace Squid.UnitTests.Services.DeploymentExecution.Packages;

public class PackageArchiveSafetyTests
{
    [Theory]
    [InlineData(null, 512)]
    [InlineData("0", 512)]
    [InlineData("-1", 512)]
    [InlineData("1 GiB", 512)]
    [InlineData(" 1024 ", 1024)]
    public void RunScriptTarScanLimit_UsesDefaultUnlessConfiguredWithPositiveMiB(string value, int expected)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string>
        {
            ["RunScript:TarMaxScanMiB"] = value
        }).Build();

        new RunScriptSetting(configuration).TarMaxScanMiB.ShouldBe(expected);
    }

    [Theory]
    [InlineData("../escape.txt")]
    [InlineData("foo/../../etc/passwd")]
    [InlineData("/etc/passwd")]
    public void EnsureArchiveEntriesAreSafe_RejectsZipSlipEntries(string hostileEntry)
    {
        var bytes = CreateZip(
            ("ok.txt", "ok"),
            (hostileEntry, "x"));

        var ex = Should.Throw<InvalidOperationException>(() =>
            PackageArchiveSafety.EnsureArchiveEntriesAreSafe(bytes, "Acme.Web", "1.0.0"));

        ex.Message.ShouldContain("zip-slip", Case.Insensitive);
        ex.Message.ShouldContain(hostileEntry);
    }

    [Fact]
    public void EnsureArchiveEntriesAreSafe_AllowsSafeZipEntries()
    {
        var bytes = CreateZip(
            ("marker.txt", "ok"),
            ("nested/appsettings.json", "{}"));

        Should.NotThrow(() =>
            PackageArchiveSafety.EnsureArchiveEntriesAreSafe(bytes, "Acme.Web", "1.0.0"));
    }

    [Theory]
    [InlineData("../escape.txt")]
    [InlineData("/etc/passwd")]
    [InlineData(@"C:\Windows\system32\x.txt")]
    public void EnsureArchiveEntriesAreSafe_RejectsHostilePlainTar(string hostileEntry)
    {
        var bytes = CreatePlainTar((hostileEntry, "x"));

        var ex = Should.Throw<InvalidOperationException>(() =>
            PackageArchiveSafety.EnsureArchiveEntriesAreSafe(bytes, "Acme.Web", "1.0.0"));

        ex.Message.ShouldContain("zip-slip", Case.Insensitive);
    }

    [Fact]
    public void EnsureArchiveEntriesAreSafe_NonTarGenericPayload_DoesNotThrowHere()
    {
        // random non-zip/non-tar.gz/non-tar bytes should not be misclassified as hostile tar
        Should.NotThrow(() =>
            PackageArchiveSafety.EnsureArchiveEntriesAreSafe(new byte[] { 1, 2, 3, 4 }, "Acme.Web", "1.0.0"));
    }

    [Theory]
    [InlineData("../escape.txt", true)]
    [InlineData("foo/../../etc/passwd", true)]
    [InlineData("/etc/passwd", true)]
    [InlineData("safe/nested.txt", false)]
    [InlineData("safe/../still-inside.txt", true)]
    public void IsUnsafeArchiveEntry_ClassifiesTraversal(string entry, bool expectedUnsafe)
    {
        PackageArchiveSafety.IsUnsafeArchiveEntry(entry).ShouldBe(expectedUnsafe);
    }

    private static byte[] CreateZip(params (string Name, string Content)[] files)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var file in files)
            {
                var entry = zip.CreateEntry(file.Name, CompressionLevel.Optimal);
                using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
                writer.Write(file.Content);
            }
        }

        return ms.ToArray();
    }

    private static byte[] CreatePlainTar(params (string Name, string Content)[] files)
    {
        using var ms = new MemoryStream();
        using (var writer = new TarWriter(ms, leaveOpen: true))
        {
            foreach (var file in files)
            {
                var contentBytes = Encoding.UTF8.GetBytes(file.Content);
                using var content = new MemoryStream(contentBytes);
                var entry = new PaxTarEntry(TarEntryType.RegularFile, file.Name)
                {
                    DataStream = content
                };
                writer.WriteEntry(entry);
            }
        }

        return ms.ToArray();
    }
}
