using System.Linq;
using Squid.Core.Services.Publishing.Inspectors;
using Squid.Message.Models.Publishing;

namespace Squid.UnitTests.Services.Publishing;

/// <summary>The signs that an app writes files it would lose with its container, over real archives.</summary>
public class WrittenFilesInspectorTests
{
    [Theory]
    [InlineData("VOLUME /data", "/data")]
    [InlineData("volume /data/  ", "/data/")]
    [InlineData("VOLUME /data /var/log/app", "/data", "/var/log/app")]
    [InlineData("VOLUME [\"/data\", \"/logs\"]", "/data", "/logs")]
    [InlineData("VOLUME /data\nVOLUME $UPLOADS", "/data", null)]
    [InlineData("VOLUME [\"/data\"", new string[] { null })]
    [InlineData("VOLUME [null]", new string[] { null })]
    [InlineData("VOLUME /data/../etc", new string[] { null })]
    [InlineData("VOLUME /a:/b", new string[] { null })]
    [InlineData("# VOLUME /data", new string[0])]
    [InlineData("VOLUME []", new string[0])]
    [InlineData("RUN echo VOLUME /data", new string[0])]
    public async Task AVolumeOfTheDockerfile_IsAFolderTheAppWrites(string line, params string[] folders)
    {
        var facts = await Inspect.ZipAsync(("Dockerfile", "FROM x\r\n" + line.Replace("\n", "\r\n") + "\r\n"));

        Found(facts).Select(f => f.Value).ShouldBe(folders);
        Found(facts).ShouldAllBe(f => f.NeedsPerson && f.Source.File == "Dockerfile" && f.Source.Line >= 2);
    }

    [Theory]
    [InlineData("composer.json", "{\n \"require\": { \"laravel/framework\": \"^11\" } }", "storage/app", 2)]
    [InlineData("config/storage.yml", "local:\n  service: Disk\n", "storage", 2)]
    [InlineData("shop/settings.py", "MEDIA_ROOT = BASE_DIR / 'media'\n", null, 1)]
    [InlineData("shop/settings.py", "DATABASES = {\n 'default': { 'ENGINE': 'django.db.backends.sqlite3' } }", null, 2)]
    [InlineData("prisma/schema.prisma", "datasource db {\n  provider = \"sqlite\"\n}", null, 2)]
    public async Task AFrameworkThatKeepsFiles_IsTold_WithItsLine(string file, string text, string folder, int line)
    {
        var facts = await Inspect.ZipAsync((file, text), ("readme.md", ""));

        Found(facts).Select(f => (f.Value, f.Source.File, f.Source.Line)).ShouldBe([(folder, file, (int?)line)]);
    }

    [Theory]
    [InlineData("composer.json", """{ "require": { "symfony/framework-bundle": "7" } }""")]
    [InlineData("config/storage.yml", "amazon:\n  service: S3\n")]
    [InlineData("shop/settings.py", "# MEDIA_ROOT = 'media'\n# 'ENGINE': 'django.db.backends.sqlite3'\nENGINE = 'django.db.backends.postgresql'\n")]
    [InlineData("prisma/schema.prisma", "  provider = \"postgresql\"\n")]
    public async Task AFrameworkThatKeepsItsFilesElsewhere_IsNot(string file, string text)
    {
        Found(await Inspect.ZipAsync((file, text), ("readme.md", ""))).ShouldBeEmpty();
    }

    [Fact]
    public async Task ManyVolumes_AreBounded()
    {
        var facts = await Inspect.ZipAsync(("Dockerfile", string.Concat(Enumerable.Range(0, 500).Select(i => $"VOLUME /d{i}\n"))));

        Found(facts).Count().ShouldBe(WrittenFilesInspector.MaxFolders);
    }

    [Fact]
    public void Key_IsStoredWithEveryPackage_AndPinned() => PackageFindingKeys.WritesFiles.ShouldBe("files.written");

    private static IEnumerable<PackageFinding> Found(PackageFacts facts) => (facts.Findings ?? []).Where(f => f.Key == PackageFindingKeys.WritesFiles);
}
