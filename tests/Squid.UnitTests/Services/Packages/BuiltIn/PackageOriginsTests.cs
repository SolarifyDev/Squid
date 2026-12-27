using Squid.Core.Services.Packages.BuiltIn;
using Squid.Message.Models.BuiltInPackages;

namespace Squid.UnitTests.Services.Packages.BuiltIn;

public class PackageOriginsTests
{
    private const string Commit = "0123456789abcdef0123456789abcdef01234567";

    // The string is stored and answered: a rename would make every stored row unreadable to clients.
    [Fact]
    public void TheKind_IsPinned() => PackageOriginKinds.Upload.ShouldBe("upload");

    [Theory]
    [InlineData(null, null)]
    [InlineData("  ", null)]
    [InlineData("abc123", null)]
    [InlineData("abc1234", "abc1234")]
    [InlineData(" 0123456789ABCDEF0123456789abcdef01234567\n", Commit)]
    [InlineData("0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef", "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef")]
    [InlineData("0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef0", null)]
    [InlineData("main; https://user:secret@example.com", null)]
    [InlineData("abc1234\nabc1234", null)]
    public void OnlyACommitId_IsKept(string given, string kept)
    {
        PackageOrigins.OfUpload(given, "aa").ShouldBe(new PackageOrigin { Kind = "upload", Commit = kept, Sha256 = "aa" });
    }

    [Fact]
    public void WhatIsStored_ReadsBack_OnlyForTheFileItDescribes()
    {
        var origin = PackageOrigins.OfUpload(Commit, "aa");
        var json = PackageOrigins.Serialize(origin);

        json.ShouldBe($$"""{"kind":"upload","commit":"{{Commit}}","sha256":"aa"}""");
        PackageOrigins.Read(json, "aa").ShouldBe(origin);
        PackageOrigins.Read(json, "bb").ShouldBeNull("the file was overwritten by a server that does not know origins");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void AVersionPushedBeforeOriginsWereKept_SaysNothing(string json)
    {
        PackageOrigins.Read(json, "aa").ShouldBeNull();
        PackageOrigins.Serialize(null).ShouldBeNull();
    }
}
