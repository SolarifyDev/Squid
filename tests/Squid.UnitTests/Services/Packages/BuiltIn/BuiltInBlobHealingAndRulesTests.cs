using System.Globalization;
using System.IO;
using System.Linq;
using Squid.Core.Services.Packages.BuiltIn;
using Squid.Core.Services.Packages.BuiltIn.Exceptions;
using Squid.Core.Services.Packages.Storage;
using Squid.Core.Validators.BuiltInPackages;
using Squid.Message.Constants;
using Squid.Message.Requests.BuiltInPackages;

namespace Squid.UnitTests.Services.Packages.BuiltIn;

[Collection("BuiltInStaging")]
public class BuiltInBlobHealingAndRulesTests
{
    private readonly PushHarness _h = new();

    private static readonly byte[] Bytes = TestArchives.Zip(("index.html", "hello"));

    private string KeyOf(byte[] bytes) => BuiltInBlobKey.For(TestArchives.Sha256Of(bytes), ".zip");

    [Fact]
    public async Task Push_WhenTheBlobIsTruncated_WritesItAgain()
    {
        await _h.Service().PushAsync(PushHarness.Push(Bytes, version: "1.0.0"), CancellationToken.None);

        _h.Blobs.Blobs[KeyOf(Bytes)] = Bytes[..(Bytes.Length / 2)];

        await _h.Service().PushAsync(PushHarness.Push(Bytes, version: "2.0.0"), CancellationToken.None);

        _h.Blobs.Blobs[KeyOf(Bytes)].ShouldBe(Bytes);
        _h.Blobs.Puts.ShouldBe(2);
    }

    [Fact]
    public async Task Push_WhenTheBlobHasTheRightSizeButOtherBytes_WritesItAgain()
    {
        await _h.Service().PushAsync(PushHarness.Push(Bytes, version: "1.0.0"), CancellationToken.None);

        var corrupt = (byte[])Bytes.Clone();

        corrupt[^5] ^= 0xFF;
        _h.Blobs.Blobs[KeyOf(Bytes)] = corrupt;

        await _h.Service().PushAsync(PushHarness.Push(Bytes, version: "2.0.0"), CancellationToken.None);

        _h.Blobs.Blobs[KeyOf(Bytes)].ShouldBe(Bytes);
    }

    // The package store's own disk, not the one the upload is staged on.
    [Theory]
    [InlineData(true, "no space is left on the disk")]
    [InlineData(false, "it has no right to write to the folder the file goes to")]
    public async Task Push_WhenTheStoreCannotTakeTheFile_SaysSoInSquidsWords_AndRecordsNoVersion(bool isFull, string reason)
    {
        _h.Blobs.OnPut = () => throw (isFull ? new IOException("There is not enough space on the disk : '/secret-folder'", 28) : new UnauthorizedAccessException("Access to the path '/secret-folder' is denied."));

        var thrown = await Should.ThrowAsync<UploadedFileNotKeptException>(() => _h.Service().PushAsync(PushHarness.Push(Bytes, version: "1.0.0"), CancellationToken.None));

        thrown.Message.ShouldBe($"The file arrived, but Squid could not keep it: {reason}.");
        _h.Packages.Rows.ShouldBeEmpty();
    }

    [Fact]
    public async Task Push_WhenTheBlobIsIntact_IsNotWrittenAgain()
    {
        await _h.Service().PushAsync(PushHarness.Push(Bytes, version: "1.0.0"), CancellationToken.None);
        await _h.Service().PushAsync(PushHarness.Push(Bytes, version: "2.0.0"), CancellationToken.None);

        _h.Blobs.Puts.ShouldBe(1);
    }

    [Fact]
    public void ListRequest_Take_IsBoundedTo1Through500()
    {
        var validator = new ListBuiltInPackagesRequestValidator();

        foreach (var ok in new[] { 1, 30, 500 }) validator.Validate(new ListBuiltInPackagesRequest { Take = ok }).IsValid.ShouldBeTrue();
        foreach (var bad in new[] { 0, -1, 501, int.MaxValue }) validator.Validate(new ListBuiltInPackagesRequest { Take = bad }).IsValid.ShouldBeFalse();

        ListBuiltInPackagesRequestValidator.MaxTake.ShouldBe(500);
    }

    // The service clamps the page to the same bound the validator accepts: a smaller silent cap would hide packages from a client that asks for a page the API accepts.
    [Fact]
    public void ListRequest_ServicePageCap_IsTheValidatorsMaximum()
    {
        BuiltInFeed.MaxPackagePageSize.ShouldBe(ListBuiltInPackagesRequestValidator.MaxTake);
    }

    [Theory]
    [InlineData("İstanbul.App")]
    [InlineData("Ünï.Code")]
    [InlineData("日本.pkg")]
    public void Ids_AreAsciiOnly(string id)
    {
        Should.Throw<InvalidPackageIdException>(() => BuiltInPackageIds.Resolve(id, null));
    }

    [Fact]
    public async Task Push_UnderTheTurkishCulture_FindsTheSamePackageWhateverTheCasing()
    {
        var previous = CultureInfo.CurrentCulture;

        CultureInfo.CurrentCulture = new CultureInfo("tr-TR");

        try
        {
            var first = await _h.Service().PushAsync(PushHarness.Push(TestArchives.Zip(("a.txt", "1")), packageId: "TITLE.Index"), CancellationToken.None);
            var second = await _h.Service().PushAsync(PushHarness.Push(TestArchives.Zip(("a.txt", "2")), packageId: "title.index"), CancellationToken.None);

            second.Package.PackageId.ShouldBe(first.Package.PackageId);
            _h.Packages.Rows.Select(r => r.PackageId).Distinct().Count().ShouldBe(1);
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }
}
