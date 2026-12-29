using System.Collections.Generic;
using System.Formats.Tar;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Common;
using Squid.Core.Services.Packages.BuiltIn;
using Squid.Core.Services.Packages.BuiltIn.Exceptions;
using Squid.Core.Services.Packages.Reading;
using Squid.Core.Services.Packages.Reading.Exceptions;
using Squid.Core.Services.Packages.Storage;
using Squid.Core.Settings.BuiltInFeed;
using Squid.Message.Models.BuiltInPackages;
using Squid.UnitTests.Services.Packages.BuiltIn;

namespace Squid.UnitTests.Services.Packages.Reading;

/// <summary>What the reader opens of a package, and what it leaves closed.</summary>
public class PackageTextReaderTests
{
    private readonly PackageReadingSetting _setting = new();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheFilesAskedFor_ComeInThatOrder_WithTheirSecretsHidden(bool tar)
    {
        var archive = Pack(tar, ("a.json", "{\"password\": \"horse\", \"port\": 1}"), ("app/Dockerfile", "FROM x"), ("other.txt", "not asked for"));

        var texts = await ReadAsync(archive, "*/Dockerfile", "a.json", "missing.txt", "*.json");

        texts.Files.Select(f => (f.Path, f.Text, f.HiddenCount)).ShouldBe([("app/Dockerfile", "FROM x", 0), ("a.json", "{\"password\": \"[hidden]\", \"port\": 1}", 1)]);
        texts.NotRead.ShouldBe([new PackageFileNotRead("missing.txt", PackageFileNotReadReasons.NotFound)]);
        texts.Names.ShouldBe(["a.json", "app/Dockerfile", "other.txt"]);
        texts.FileCount.ShouldBe(3);
    }

    [Theory]
    [InlineData(".env")]
    [InlineData("app/.env.production")]
    [InlineData("app/.ENV")]
    [InlineData("app/.env ")]
    [InlineData("prod.env")]
    [InlineData(".envrc")]
    [InlineData("server.pem")]
    [InlineData("server.pem.bak")]
    [InlineData("server.pem ")]
    [InlineData("cert.pfx")]
    [InlineData("a.KEY")]
    [InlineData("id_ed25519")]
    [InlineData(".npmrc")]
    [InlineData("home/.netrc")]
    [InlineData(".docker/config.json")]
    [InlineData(".kube/config")]
    [InlineData("my-kubeconfig.yaml")]
    [InlineData(".aws/credentials")]
    [InlineData(".git/config")]
    [InlineData("infra/terraform.tfstate.backup")]
    [InlineData("secrets.json")]
    [InlineData("db/seed.sql")]
    [InlineData("users.csv")]
    [InlineData("app.log")]
    [InlineData("config.php.bak")]
    [InlineData("home/.bash_history")]
    [InlineData(".psql_history")]
    [InlineData("auth.json")]
    [InlineData(".yarnrc.yml")]
    [InlineData("wp-config.php")]
    [InlineData("local.settings.json")]
    [InlineData("config/credentials.yml.enc")]
    [InlineData("my-service-account.json")]
    [InlineData("shop-firebase-adminsdk-ab.json")]
    [InlineData("client_secret_1.json")]
    [InlineData("db-password.txt")]
    [InlineData("api_tokens.yaml")]
    [InlineData("password")]
    [InlineData("secrets/db.conf")]
    [InlineData("env")]
    [InlineData("env.production")]
    public async Task AFileThatMayHoldASecret_IsNeverOpened(string path)
    {
        var texts = await ReadAsync(Pack(false, (path, "horse")), path);

        texts.Files.ShouldBeEmpty();
        texts.NotRead.ShouldBe([new PackageFileNotRead(path, PackageFileNotReadReasons.MayHoldSecret)]);
    }

    [Theory]
    [InlineData(".env.example")]
    [InlineData("app/.env.sample")]
    [InlineData("docker/config.json")]
    [InlineData("src/keyboard.js")]
    [InlineData("src/token-list.tsx")]
    [InlineData("src/environment.ts")]
    [InlineData("src/history.json")]
    [InlineData("logs/readme.md")]
    [InlineData("src/environment.ts")]
    public async Task AFileThatOnlySoundsLikeOne_IsRead(string path) => (await ReadAsync(Pack(false, (path, "")), path)).Files.Single().Path.ShouldBe(path);

    [Fact]
    public async Task AKeyFileUnderAnotherName_ShowsNothingOfTheKey()
        => (await ReadAsync(Pack(false, ("notes.txt", "-----BEGIN PRIVATE KEY-----\nQUJD\n-----END PRIVATE KEY-----")), "notes.txt")).Files.Single().Text.ShouldBe("[hidden]\n\n");

    [Theory]
    [InlineData(false, "../outside.txt")]
    [InlineData(true, "../outside.txt")]
    [InlineData(false, "a/../../outside.txt")]
    [InlineData(false, "/etc/outside.txt")]
    [InlineData(false, "C:/outside.txt")]
    public async Task APathThatLeadsOut_IsNotOpened(bool tar, string path)
    {
        var texts = await ReadAsync(Pack(tar, (path, "text")), "*outside.txt", path);

        texts.Files.ShouldBeEmpty();
        texts.NotRead.ShouldBe([new PackageFileNotRead(path, PackageFileNotReadReasons.OutsidePackage)]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ALink_IsNotOpened(bool tar)
    {
        var texts = await ReadAsync(tar ? TarWithLink("link.txt", "../../etc/passwd") : ZipWithLink("link.txt", "../../etc/passwd"), "link.txt");

        texts.Files.ShouldBeEmpty();
        texts.NotRead.ShouldBe([new PackageFileNotRead("link.txt", PackageFileNotReadReasons.NotAFile)]);
    }

    [Theory]
    [InlineData(new byte[] { 0x61, 0xC3, 0x28 })]
    [InlineData(new byte[] { 0x61, 0x00, 0x62 })]
    [InlineData(new byte[] { 0xFF, 0xFE, 0x61, 0x00 })]
    public async Task WhatIsNoUtf8Text_IsNotShown(byte[] content)
    {
        var texts = await ReadAsync(ZipBytes("a.txt", content), "a.txt");

        texts.Files.ShouldBeEmpty();
        texts.NotRead.Single().Reason.ShouldBe(PackageFileNotReadReasons.NotText);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFileOverTheLimit_IsLeftOut_AndOneAtTheLimitIsRead(bool tar)
    {
        _setting.MaxFileBytes = 10;

        var texts = await ReadAsync(Pack(tar, ("big.txt", new string(' ', 11)), ("fits.txt", new string(' ', 10))), "big.txt", "fits.txt");

        texts.Files.Single().Path.ShouldBe("fits.txt");
        texts.NotRead.ShouldBe([new PackageFileNotRead("big.txt", PackageFileNotReadReasons.TooLarge)]);
    }

    [Fact]
    public async Task AFileLargerThanTheArchiveSays_IsNotReadPastTheLimit()
    {
        _setting.MaxFileBytes = 10;

        var texts = await ReadAsync(WithDeclaredSize(Pack(false, ("big.txt", new string(' ', 5000))), 5), "big.txt");

        texts.Files.ShouldAllBe(f => f.Text.Length <= 10);
    }

    [Theory]
    [InlineData(1, 100, "a.txt")]
    [InlineData(9, 7, "a.txt")]
    [InlineData(9, 8, "a.txt", "b.txt")]
    public async Task FilesOverTheNumberOrTheTotal_AreLeftOut_TheFirstOnesAskedForStay(int files, int bytes, params string[] read)
    {
        _setting.MaxFiles = files;
        _setting.MaxTotalBytes = bytes;

        var texts = await ReadAsync(Pack(false, ("b.txt", "bbbb"), ("a.txt", "aaaa")), "a.txt", "b.txt");

        texts.Files.Select(f => f.Path).ShouldBe(read);
        texts.NotRead.Select(n => (n.Path, n.Reason)).ShouldBe(new[] { "a.txt", "b.txt" }.Except(read).Select(p => (p, PackageFileNotReadReasons.OverLimit)));
    }

    [Fact]
    public async Task Names_AreCut_AndTheirNumberIsNot()
    {
        _setting.MaxNames = 1;

        var texts = await ReadAsync(Pack(false, ("a.txt", ""), ("b.txt", "")), "b.txt");

        texts.Names.ShouldBe(["a.txt"]);
        texts.FileCount.ShouldBe(2);
        texts.Files.Count.ShouldBe(1);
    }

    [Fact]
    public async Task AFileWithAVeryLongPath_IsCounted_ButNeitherNamedNorRead()
    {
        var shown = string.Concat(Enumerable.Repeat("a/", 255)) + "bb";
        var tooLong = shown + "b";

        var texts = await ReadAsync(Pack(true, (shown, "1"), (tooLong, "2")), shown, tooLong);

        texts.Names.ShouldBe([shown]);
        texts.Files.Select(f => f.Path).ShouldBe([shown]);
        texts.NotRead.ShouldBeEmpty();
        texts.FileCount.ShouldBe(2);
    }

    [Fact]
    public async Task AFileWhoseSecretsAreNotFoundInTime_IsNotShown()
    {
        _setting.MaxTimePerFile = TimeSpan.Zero;

        var texts = await ReadAsync(Pack(false, ("a.txt", "a")), "a.txt");

        texts.Files.ShouldBeEmpty();
        texts.NotRead.Single().Reason.ShouldBe(PackageFileNotReadReasons.NotChecked);
        texts.Names.ShouldBe(["[hidden]"]);
    }

    [Fact]
    public async Task ACredentialInAPath_IsHidden()
    {
        const string path = "logs/k3v9x2m7q8w1z5t4r6y0.txt";

        var texts = await ReadAsync(Pack(false, (path, "a")), path, "k3v9x2m7q8w1z5t4r6y0");

        texts.Names.Concat(texts.Files.Select(f => f.Path)).Concat(texts.NotRead.Select(n => n.Path)).ShouldAllBe(p => !p.Contains("k3v9"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OfTwoFilesWithOnePath_TheLastIsRead_AsWhoeverUnpacksItGetsIt(bool tar)
        => (await ReadAsync(Pack(tar, ("a.txt", "first"), ("a.txt", "last")), "a.txt")).Files.Single().Text.ShouldBe("last");

    [Fact]
    public async Task AnArchiveThatUnpacksToTooMuch_IsRefused()
    {
        _setting.MaxUnpackedBytes = 100_000;

        await Should.ThrowAsync<PackageArchiveLimitExceededException>(() => ReadAsync(Pack(true, ("big.bin", new string(' ', 200_000)), ("a.txt", "a")), "a.txt"));
    }

    [Fact]
    public async Task ReadingThatTakesTooLong_Ends()
    {
        _setting.MaxTime = TimeSpan.FromMilliseconds(50);

        await Should.ThrowAsync<PackageReadingTimedOutException>(() => new World(Pack(false, ("a.txt", "a")), _setting) { StoreNeverAnswers = true }.ReadAsync(["a.txt"]));
    }

    [Fact]
    public async Task ACallerThatGivesUp_IsNotToldOfALimit()
        => await Should.ThrowAsync<OperationCanceledException>(() => new World(Pack(false, ("a.txt", "a")), _setting).ReadAsync(["a.txt"], ct: new CancellationToken(canceled: true)));

    [Fact]
    public async Task APackageOverTheLimit_IsNotCopied()
    {
        _setting.MaxPackageBytes = 10;

        await Should.ThrowAsync<PackageTooLargeException>(() => ReadAsync(Pack(false, ("a.txt", "a")), "a.txt"));
    }

    // === which version ===

    [Fact]
    public async Task AVersionUploadedAgain_IsNotReadForTheOldFile()
        => await Should.ThrowAsync<PackageContentChangedException>(() => new World(Pack(false, ("a.txt", "a")), _setting).ReadAsync(["a.txt"], sha256: new string('0', 64)));

    [Fact]
    public async Task AFileTheStoreAltered_IsNotRead()
    {
        var world = new World(Pack(false, ("a.txt", "a")), _setting);

        world.AlterStoredFile(Pack(false, ("a.txt", "b")));

        await Should.ThrowAsync<BuiltInPackageIntegrityException>(() => world.ReadAsync(["a.txt"]));
    }

    [Fact]
    public async Task AnUnknownVersion_AndOneWhoseFileIsGone_AreSaidSo()
    {
        var world = new World(Pack(false, ("a.txt", "a")), _setting);

        await Should.ThrowAsync<BuiltInPackageNotFoundException>(() => world.ReadAsync(["a.txt"], version: "9.9.9"));

        world.Row.BlobDeletedDate = DateTimeOffset.UtcNow;

        await Should.ThrowAsync<BuiltInPackageNoLongerStoredException>(() => world.ReadAsync(["a.txt"]));
    }

    [Fact]
    public async Task ADamagedArchive_IsRefused()
        => await Should.ThrowAsync<PackageArchiveRejectedException>(() => ReadAsync(Pack(false, ("a.txt", "a"))[..40], "a.txt"));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheCopyOnThisServer_IsRemoved_AlsoAfterAFailure(bool damaged)
    {
        var archive = Pack(false, ("a.txt", $"{Guid.NewGuid()}"));
        var folder = ServerPrivateDirectory.Resolve(UploadStager.StagingFolderName);
        var world = new World(damaged ? archive[..60] : archive, _setting);

        try { await world.ReadAsync(["a.txt"]); }
        catch (PackageArchiveRejectedException) { }

        // By content: other tests put their files into the same folder at the same time.
        Directory.GetFiles(folder).Where(f => HoldsSame(f, world.Archive)).ShouldBeEmpty();
    }

    private static bool HoldsSame(string file, byte[] content)
    {
        try { return File.ReadAllBytes(file).SequenceEqual(content); }
        catch (IOException) { return false; }
    }

    private Task<PackageTexts> ReadAsync(byte[] archive, params string[] files) => new World(archive, _setting).ReadAsync(files);

    private static byte[] Pack(bool tar, params (string Name, string Content)[] files) => tar ? TestArchives.TarGz(files) : TestArchives.Zip(files);

    private static byte[] ZipBytes(string name, byte[] content, int attributes = 0)
    {
        using var buffer = new MemoryStream();

        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            var entry = zip.CreateEntry(name);

            entry.ExternalAttributes = attributes;

            using var stream = entry.Open();

            stream.Write(content);
        }

        return buffer.ToArray();
    }

    private static byte[] ZipWithLink(string name, string target) => ZipBytes(name, Encoding.UTF8.GetBytes(target), unchecked((int)0xA1FF0000));

    private static byte[] TarWithLink(string name, string target)
    {
        using var buffer = new MemoryStream();

        using (var gzip = new GZipStream(buffer, CompressionLevel.Fastest, leaveOpen: true))
        using (var tar = new TarWriter(gzip, TarEntryFormat.Pax, leaveOpen: false))
            tar.WriteEntry(new PaxTarEntry(TarEntryType.SymbolicLink, name) { LinkName = target });

        return buffer.ToArray();
    }

    // The size of the one file, as the directory at the end of the zip states it.
    private static byte[] WithDeclaredSize(byte[] zip, int size)
    {
        var directory = zip.AsSpan().IndexOf(new byte[] { 0x50, 0x4B, 0x01, 0x02 });

        BitConverter.GetBytes(size).CopyTo(zip, directory + 24);

        return zip;
    }

    private sealed class World
    {
        private readonly FakeBuiltInPackageDataProvider _packages = new();
        private readonly InMemoryBlobStore _store = new();
        private readonly PackageTextReader _reader;

        public World(byte[] archive, PackageReadingSetting setting)
        {
            var registry = new Mock<IPackageBlobStoreRegistry>();

            registry.Setup(r => r.ResolveAsync(1, It.IsAny<CancellationToken>())).Returns(async (int _, CancellationToken ct) =>
            {
                if (StoreNeverAnswers) await Task.Delay(Timeout.Infinite, ct);

                return _store;
            });

            Archive = archive;
            Row = _packages.Seed(5, "shop", "1.0.0", TestArchives.Sha256Of(archive));
            Row.SizeBytes = archive.Length;
            _store.Blobs[Row.BlobKey] = archive;
            _reader = new PackageTextReader(_packages, registry.Object, setting);
        }

        public bool StoreNeverAnswers { get; init; }

        public byte[] Archive { get; }

        public BuiltInPackage Row { get; }

        public void AlterStoredFile(byte[] content) => _store.Blobs[Row.BlobKey] = content;

        public Task<PackageTexts> ReadAsync(IReadOnlyList<string> files, string version = "1.0.0", string sha256 = null, CancellationToken ct = default)
            => _reader.ReadAsync(new PackageTextRequest(5, "shop", version, sha256 ?? Row.Sha256, files), ct);
    }
}
