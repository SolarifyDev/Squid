using System.Diagnostics;
using System.Formats.Tar;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Squid.Core.Services.DeploymentExecution.Ssh.Packages;

namespace Squid.UnitTests.Services.DeploymentExecution.Targets.Ssh;

/// <summary>
/// Runs the whole script the server sends to an SSH target, with the machine's own bash, unzip and tar, against a home folder of its own.
/// Tier: high fidelity for the script; the SSH connection is not part of it. The unzip of macOS refuses links that lead out of a folder, so those rows run on Linux only.
/// </summary>
public sealed class SshPackageInstallScriptTests : IDisposable
{
    private const string Marker = ".squid-installed.json";
    private const string Untouched = "untouched";

    private readonly string _root = Directory.CreateTempSubdirectory("squid-ssh-install-").FullName;

    private string Home => Path.Combine(_root, "home");
    private string Outside => Path.Combine(_root, "outside");
    private string OutsideFile => Path.Combine(Outside, "file.txt");

    public SshPackageInstallScriptTests()
    {
        Directory.CreateDirectory(Path.Combine(Home, ".squid", "Packages"));
        Directory.CreateDirectory(Outside);
        File.WriteAllText(OutsideFile, Untouched);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Theory]
    [InlineData("zip", "file.txt")]
    [InlineData("zip", "")]
    [InlineData("zip", "missing.txt")]
    [InlineData("tar.gz", "file.txt")]
    [InlineData("tar.gz", "")]
    [InlineData("tar.gz", "missing.txt")]
    public void TheMarker_IsNotWrittenThroughALinkOfItsName(string format, string target)
    {
        if (!CanRun(format)) return;

        var installed = Install(format, "Versioned", new Entry("app.txt", "new"), new Entry(Marker, LinkTo: Path.Combine(Outside, target)));

        ShouldHaveMarker(installed);
        OutsideShouldBeUntouched();
    }

    [Theory]
    [InlineData("zip")]
    [InlineData("tar.gz")]
    public void TheMarker_TakesThePlaceOfAFolderOfItsName(string format)
    {
        if (!CanRun(format)) return;

        ShouldHaveMarker(Install(format, "Versioned", new Entry("app.txt", "new"), new Entry(Marker + "/inside.txt", "x")));
    }

    [Theory]
    [InlineData("zip")]
    [InlineData("tar.gz")]
    public void ACustomFolder_KeepsEarlierFiles_ButNotBelowALinkOfTheNewPackage(string format)
    {
        if (!CanRun(format)) return;

        Install(format, "Custom", new Entry("app.txt", "old"), new Entry("kept/deep/a.txt", "old"), new Entry("data/a.txt", "old"), new Entry("data/deep/b.txt", "old"), new Entry("one.txt", "old"));

        var installed = Install(format, "Custom", new Entry("app.txt", "new"), new Entry("data", LinkTo: Outside), new Entry("one.txt", LinkTo: Path.Combine(Outside, "missing.txt")));

        File.ReadAllText(Path.Combine(installed, "app.txt")).ShouldBe("new");
        File.ReadAllText(Path.Combine(installed, "kept/deep/a.txt")).ShouldBe("old");
        new FileInfo(Path.Combine(installed, "data")).LinkTarget.ShouldBe(Outside);
        ShouldHaveMarker(installed);
        OutsideShouldBeUntouched();
    }

    // The link comes first in the archive and a file "inside" it second: a tool that follows its own link would write outside while unpacking.
    [Theory]
    [InlineData("zip")]
    [InlineData("tar.gz")]
    public void Unpacking_DoesNotWriteThroughALinkOfTheSameArchive(string format)
    {
        if (!CanRun(format)) return;

        Run(format, "Versioned", [new Entry("data", LinkTo: Outside), new Entry("data/file.txt", "changed"), new Entry("data/more.txt", "added")]);

        OutsideShouldBeUntouched();
    }

    private static bool CanRun(string format) => OperatingSystem.IsLinux() || (OperatingSystem.IsMacOS() && format != "zip");

    private void ShouldHaveMarker(string installed)
    {
        var marker = new FileInfo(Path.Combine(installed, Marker));

        marker.Exists.ShouldBeTrue();
        marker.LinkTarget.ShouldBeNull();
        File.ReadAllText(marker.FullName).ShouldStartWith("{\"packageId\":\"Acme.Web\",\"version\":\"1.0.0\"");
    }

    private void OutsideShouldBeUntouched()
    {
        Directory.GetFileSystemEntries(Outside, "*", SearchOption.AllDirectories).ShouldBe([OutsideFile], "the install wrote into a folder that is not its own");
        File.ReadAllText(OutsideFile).ShouldBe(Untouched, "the install changed a file that is not its own");
    }

    private string Install(string format, string mode, params Entry[] entries)
    {
        var (exitCode, output) = Run(format, mode, entries);

        exitCode.ShouldBe(0, output);

        return mode == "Custom" ? Path.Combine(_root, "custom") : Path.Combine(Home, ".squid/Applications/Prod/Web/Acme.Web/1.0.0");
    }

    private (int ExitCode, string Output) Run(string format, string mode, Entry[] entries)
    {
        var archive = Path.Combine(Home, ".squid", "Packages", $"Acme.Web.1.0.0.{format}");

        if (format == "zip") WriteZip(archive, entries); else WriteTar(archive, entries);

        var script = Path.Combine(_root, "install.sh");

        File.WriteAllText(script, SshPackageDeploymentScriptBuilder.Build(new SshPackageDeployScriptModel
        {
            ExpectedSha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(archive))).ToLowerInvariant(),
            Mode = mode,
            EnvironmentSegment = "Prod",
            ProjectSegment = "Web",
            PackageSegment = "Acme.Web",
            VersionSegment = "1.0.0",
            CustomInstallationDirectory = Path.Combine(_root, "custom"),
            PackageId = "Acme.Web",
            PackageVersion = "1.0.0",
            ArchiveFileName = Path.GetFileName(archive)
        }));

        return RunBash(script);
    }

    private (int ExitCode, string Output) RunBash(string script)
    {
        var start = new ProcessStartInfo("bash", [script]) { RedirectStandardOutput = true, RedirectStandardError = true };
        start.Environment["HOME"] = Home;

        using var process = Process.Start(start)!;
        var errors = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEnd();

        process.WaitForExit();

        return (process.ExitCode, output + errors.Result);
    }

    private static void WriteZip(string path, Entry[] entries)
    {
        const int symbolicLink = 0xA1FF << 16;

        File.Delete(path);

        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);

        foreach (var entry in entries)
        {
            // Not compressed, as git archive stores a link; the unzip of busybox refuses a compressed one.
            var added = zip.CreateEntry(entry.Name, entry.LinkTo != null ? CompressionLevel.NoCompression : CompressionLevel.Fastest);

            if (entry.LinkTo != null) added.ExternalAttributes = symbolicLink;

            using var content = added.Open();

            content.Write(Encoding.UTF8.GetBytes(entry.LinkTo ?? entry.Content));
        }
    }

    private static void WriteTar(string path, Entry[] entries)
    {
        using var gzip = new GZipStream(File.Create(path), CompressionLevel.Fastest);
        using var tar = new TarWriter(gzip);

        foreach (var entry in entries)
        {
            tar.WriteEntry(entry.LinkTo != null
                ? new PaxTarEntry(TarEntryType.SymbolicLink, entry.Name) { LinkName = entry.LinkTo }
                : new PaxTarEntry(TarEntryType.RegularFile, entry.Name) { DataStream = new MemoryStream(Encoding.UTF8.GetBytes(entry.Content)) });
        }
    }

    private sealed record Entry(string Name, string Content = "", string LinkTo = null);
}
