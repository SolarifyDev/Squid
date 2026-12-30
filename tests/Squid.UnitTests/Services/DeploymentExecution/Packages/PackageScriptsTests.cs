using System.Formats.Tar;
using System.IO;
using System.IO.Compression;
using System.Linq;
using Squid.Core.Services.DeploymentExecution.Packages;
using Squid.Core.Services.Packages.BuiltIn;

namespace Squid.UnitTests.Services.DeploymentExecution.Packages;

/// <summary>Which files of a package are scripts the target would run: the same answer when a package arrives and when it is sent, for a zip and a tar.gz.</summary>
public sealed class PackageScriptsTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("squid-package-scripts-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Theory]
    [InlineData("PreDeploy.sh", "PreDeploy.sh")]
    [InlineData("PostDeploy.sh", "PostDeploy.sh")]
    [InlineData("PreDeploy.ps1", "PreDeploy.ps1")]
    [InlineData("PostDeploy.ps1", "PostDeploy.ps1")]
    [InlineData("predeploy.SH", "predeploy.SH")]
    [InlineData("././PreDeploy.sh", "PreDeploy.sh")]
    [InlineData(".\\PreDeploy.ps1", "PreDeploy.ps1")]
    [InlineData("PreDeploy.ps1. .", "PreDeploy.ps1")]
    [InlineData("PreDeploy.ps1:$DATA", "PreDeploy.ps1")]
    [InlineData("app/PreDeploy.sh", null)]
    [InlineData("PreDeploy.sh/", null)]
    [InlineData("PreDeploy", null)]
    [InlineData("PreDeploy.sh.bak", null)]
    [InlineData("Deploy.sh", null)]
    [InlineData("./", null)]
    [InlineData("", null)]
    public void NameOf_IsWhatTheTargetWouldFind(string entry, string expected) => PackageScripts.NameOf(entry).ShouldBe(expected);

    // The names squid-calamari's ConventionScriptResolver and the SSH script look for.
    [Fact]
    public void TheNames_AreTheOnesTheTargetLooksFor() => PackageScripts.Names.Order(StringComparer.Ordinal).ShouldBe(["PostDeploy.ps1", "PostDeploy.sh", "PreDeploy.ps1", "PreDeploy.sh"]);

    [Theory]
    [InlineData("web.zip")]
    [InlineData("web.nupkg")]
    [InlineData("web.tar.gz")]
    [InlineData("web.TGZ")]
    public void ArrivingAndSending_FindTheSame(string fileName)
    {
        var path = Write(fileName, "./app.js", "./postdeploy.ps1", "PreDeploy.sh", "sub/PostDeploy.sh");
        var format = fileName.EndsWith("gz", StringComparison.OrdinalIgnoreCase) ? BuiltInPackageFormat.TarGz : BuiltInPackageFormat.Zip;

        PackageScripts.FindIn(path).ShouldBe(["PreDeploy.sh", "postdeploy.ps1"]);
        PackageArchiveInspector.Inspect(path, format, "web", ArchiveLimits.Default).PackageScripts.ShouldBe(["PreDeploy.sh", "postdeploy.ps1"]);
    }

    // On the target a link is found and run like the file it leads to; a folder is not.
    [Theory]
    [InlineData(TarEntryType.SymbolicLink, true)]
    [InlineData(TarEntryType.HardLink, true)]
    [InlineData(TarEntryType.Directory, false)]
    public void ATarEntryThatIsNoFile_CountsWhenItCanBeRun(TarEntryType type, bool counts)
    {
        var path = Path.Combine(_folder, "web.tar.gz");

        using (var tar = new TarWriter(new GZipStream(File.Create(path), CompressionLevel.Fastest)))
        {
            var entry = new PaxTarEntry(type, "PreDeploy.sh");

            if (type != TarEntryType.Directory) entry.LinkName = "run.sh";

            tar.WriteEntry(entry);
        }

        PackageScripts.FindIn(path).Count.ShouldBe(counts ? 1 : 0);
        PackageArchiveInspector.Inspect(path, BuiltInPackageFormat.TarGz, "web", ArchiveLimits.Default).PackageScripts.Count.ShouldBe(counts ? 1 : 0);
    }

    [Theory]
    [InlineData("web.zip")]
    [InlineData("web.tar.gz")]
    [InlineData("web.7z")]
    public void AnArchiveThatCannotBeRead_IsNotOneWithoutScripts(string fileName)
    {
        var path = Path.Combine(_folder, fileName);

        File.WriteAllText(path, "not an archive");

        PackageScripts.FindIn(path).ShouldBeNull();
    }

    private string Write(string fileName, params string[] entries)
    {
        var path = Path.Combine(_folder, fileName);

        if (fileName.EndsWith("gz", StringComparison.OrdinalIgnoreCase))
        {
            using var tar = new TarWriter(new GZipStream(File.Create(path), CompressionLevel.Fastest));

            foreach (var entry in entries) tar.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, entry) { DataStream = new MemoryStream(new byte[700]) });
        }
        else
        {
            using var zip = ZipFile.Open(path, ZipArchiveMode.Create);

            foreach (var entry in entries) zip.CreateEntry(entry);
        }

        return path;
    }
}
