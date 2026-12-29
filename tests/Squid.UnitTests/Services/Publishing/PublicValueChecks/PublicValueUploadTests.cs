using System.Collections.Generic;
using System.IO;
using System.Linq;
using Squid.Core.Services.Packages.BuiltIn;
using Squid.Core.Services.Publishing;
using Squid.Core.Services.Publishing.Inspectors;
using Squid.Core.Services.Publishing.Inspectors.Variables;
using Squid.Core.Services.Publishing.PublicValueChecks;
using Squid.Core.Services.Security;
using Squid.UnitTests.Services.Packages.BuiltIn;

namespace Squid.UnitTests.Services.Publishing.PublicValueChecks;

/// <summary>What an upload keeps of the values a build would make public.</summary>
public class PublicValueUploadTests
{
    private const string Secret = "sk_live_n0body-may-read-this";

    private readonly PushHarness _harness = new();

    [Theory]
    [InlineData("")]
    [InlineData("shop/")]
    public async Task AnUpload_KeepsWhereEachPublicValueIs_AndNeverTheValue(string folder)
    {
        var answer = await PushAsync((folder + ".env", $"DATABASE_URL=postgres://a:{Secret}@db/x\nVITE_STRIPE={Secret}\nVITE_TITLE=Shop"), (folder + "package.json", "{}"), (folder + "sub/.env", "VITE_ELSEWHERE=1"));

        var row = _harness.Packages.Rows.Single();

        Record().Values.Select(v => (v.Name, v.File, v.Line, v.LooksPrivate)).ShouldBe([("VITE_STRIPE", ".env", 2, true), ("VITE_TITLE", ".env", 3, false)]);
        Record().ShouldSatisfyAllConditions(r => r.Rules.ShouldBe(PublicValueRecord.CurrentRules), r => r.Sha256.ShouldBe(row.Sha256), r => r.NotRead.ShouldBeEmpty());
        (row.PublicValues + row.Facts).ShouldNotContain(Secret);

        var said = System.Text.Json.JsonSerializer.Serialize(answer);

        said.ShouldNotContain(Secret);
        Record().Values.ShouldAllBe(v => v.Hash.Length == 64 && !said.Contains(v.Hash));
        said.ShouldNotContain(Record().KeyMark);
    }

    // Any of these could hide a line, so what they hold counts as private.
    [Fact]
    public async Task AFileThatCannotBeLookedThrough_IsKeptAsNotRead()
    {
        var many = string.Concat(Enumerable.Range(0, FoundPublicValues.MaxPerFile + 1).Select(i => $"VITE_N{i}=1\n"));

        await PushAsync((".env", "VITE_A=1\n" + new string('#', PackageArchiveTextReader.MaxTextBytes)), (".env.local", many), (".env.production", $"VITE_{new string('N', FoundPublicValues.MaxNameLength)}=1"), (".env.production.local", "VITE_A=2"), ("sub/.env", "VITE_A=1"), ("package.json", "{}"));

        Record().NotRead.ShouldBe([".env", ".env.local", ".env.production"]);
    }

    // One of the two is what a build on the target finds there, and which one depends on its file system.
    [Theory]
    [InlineData("./.env")]
    [InlineData(".//.env")]
    public void AFileThatIsThereTwice_CountsAsNotRead(string again)
    {
        var scanner = new PackageArchiveScanner(new HashSet<string>(), new HashSet<string>(), PublicValues.Files);

        foreach (var path in new[] { ".env", again, "package.json" })
            if (scanner.Observe(path)) scanner.Captured(path, $"VITE_A={path}");

        FoundPublicValues.Of(scanner.Finish()).NotRead.ShouldBe([".env"]);
    }

    // Whatever an inspector is given may end up in the facts, which are shown.
    [Fact]
    public void WhatAnEnvironmentFileHolds_IsGivenToNoInspector()
    {
        var scanner = new PackageArchiveScanner(new HashSet<string>(), new HashSet<string> { ".env", "package.json" }, PublicValues.Files);

        foreach (var path in new[] { ".env", "package.json" })
            if (scanner.Observe(path)) scanner.Captured(path, "text");

        scanner.Finish().Texts.Keys.ShouldBe(["package.json"]);
    }

    [Fact]
    public async Task ANameInAnotherCase_IsLookedThroughAsWell()
    {
        await PushAsync((".ENV", $"VITE_STRIPE={Secret}"), ("package.json", "{}"));

        Record().Values.Single().ShouldSatisfyAllConditions(v => v.File.ShouldBe(".ENV"), v => v.LooksPrivate.ShouldBeTrue());
    }

    [Fact]
    public async Task FourLargeFiles_TakeNothingFromTheOtherFilesThatAreRead()
    {
        _harness.Inspectors.Add(new DockerfileInspector());

        var filler = "#" + new string('x', PackageArchiveTextReader.MaxTextBytes - 100);

        await PushAsync([.. PublicValues.Files.Select(f => (f, filler)), ("Dockerfile", "FROM node:22\nEXPOSE 4000\n")]);

        Record().NotRead.ShouldBeEmpty();
        _harness.Packages.Rows.Single().Facts.ShouldContain("4000");
    }

    [Fact]
    public async Task AFaultInTheReading_NeverFailsTheUpload_AndLeavesTheVersionUnknown()
    {
        var keys = new Mock<IMasterKeyProvider>();
        keys.Setup(k => k.GetActiveKey()).Throws(new InvalidOperationException("no key ring"));
        _harness.Hasher = new PublicValueHasher(keys.Object);

        await PushAsync((".env", "VITE_A=1"), ("package.json", "{}"));

        _harness.Packages.Rows.Single().PublicValues.ShouldBeNull();
        FoundPublicValues.Of(null).ShouldBeNull("a fault while reading is the same: nothing is known");
    }

    // Whoever is told to upload a version again gets the same version back, because its files are the same. It has to be known better then.
    [Theory]
    [InlineData("nothing", 1)]
    [InlineData("broken", 1)]
    [InlineData("other rules", 1)]
    [InlineData("other key", 1)]
    [InlineData("other file", 1)]
    [InlineData("current", 0)]
    public async Task UploadingTheSameFilesAgain_ReplacesWhatIsNotKnownWell(string before, int learned)
    {
        await PushAsync((".env", "VITE_A=1"), ("package.json", "{}"));

        var row = _harness.Packages.Rows.Single();
        var current = row.PublicValues;

        row.PublicValues = before switch
        {
            "nothing" => null,
            "broken" => "{\"rules\":\"x\"}",
            "other rules" => (Record() with { Rules = PublicValueRecord.CurrentRules - 1 }).Serialize(),
            "other key" => (Record() with { KeyMark = "other" }).Serialize(),
            "other file" => (Record() with { Sha256 = "other" }).Serialize(),
            _ => current
        };

        await PushAsync((".env", "VITE_A=1"), ("package.json", "{}"));

        _harness.Packages.Rows.Single().PublicValues.ShouldBe(current);
        _harness.Packages.Learned.ShouldBe(learned);
    }

    [Theory]
    [InlineData(4, "app", "NAME", "value")]
    [InlineData(3, "app2", "NAME", "value")]
    [InlineData(3, "app", "NAME2", "value")]
    [InlineData(3, "app", "NAME", "value2")]
    [InlineData(3, "app", "NAMEv", "alue")]
    public void TheHash_ChangesWithEachOfItsParts(int spaceId, string packageId, string name, string value)
    {
        var hasher = PublicValueTestSupport.HasherWith("a key");

        hasher.Of(spaceId, packageId, name, value).ShouldNotBe(hasher.Of(3, "app", "NAME", "value"));
        PublicValueTestSupport.HasherWith("another").Of(3, "app", "NAME", "value").ShouldNotBe(hasher.Of(3, "app", "NAME", "value"));
        hasher.Of(3, "APP", "NAME", "value").ShouldBe(hasher.Of(3, "app", "NAME", "value"), "package ids are the same in any case");
    }

    // Stored confirmations depend on it: a change here asks everybody again.
    [Fact]
    public void TheHash_StaysTheSame() => PublicValueTestSupport.HasherWith("a key").Of(3, "app", "NAME", "value").ShouldBe("d199f242f48a7cb60ed484ac46aa3a9e7c5459da2fe84fbca47c5b77b3b0ebaf");

    [Theory]
    [InlineData(new byte[0])]
    [InlineData(new byte[] { 0, 0, 0 })]
    public void WithoutAKey_NothingIsHashed(byte[] key)
    {
        var hasher = new PublicValueHasher(Mock.Of<IMasterKeyProvider>(k => k.GetActiveKey() == new MasterKeyEntry(0, key, false)));

        hasher.KeyMark.ShouldBeNull();
        hasher.Of(3, "app", "NAME", "value").ShouldBeNull();
    }

    [Fact]
    public void AValue_IsNotWrittenWithItsRecord() => new PublicValue("VITE_A", ".env", 1, Secret).ToString().ShouldBe("VITE_A (.env:1)");

    private PublicValueRecord Record() => PublicValueRecord.Read(_harness.Packages.Rows.Single());

    private Task<Squid.Message.Commands.BuiltInPackages.PushBuiltInPackageResponseData> PushAsync(params (string, string)[] files) => _harness.Service().PushAsync(PushHarness.Push(TestArchives.Zip(files)), CancellationToken.None);
}
