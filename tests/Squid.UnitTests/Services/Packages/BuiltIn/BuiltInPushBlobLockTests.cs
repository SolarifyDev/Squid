using System.Linq;

namespace Squid.UnitTests.Services.Packages.BuiltIn;

/// <summary>
/// A push that reuses a stored file must hold the file's lock from its existence check until its row is inserted, or a delete could remove the file in between. This is
/// the seam test of that: it goes red when the push stops calling the lock, which the tests of the lock alone would never notice.
/// </summary>
[Collection("BuiltInStaging")]
public class BuiltInPushBlobLockTests
{
    private static readonly byte[] WebV1 = TestArchives.Zip(("index.html", "one"));

    [Fact]
    public async Task Push_WritesTheBlobAndInsertsTheRow_BothWhileHoldingTheLockOfThatFile()
    {
        var h = new PushHarness();
        var writtenInside = false;
        var insertedInside = false;

        h.Blobs.OnPut = () => writtenInside = h.BlobLock.Held;
        h.Packages.BeforeInsert = _ => insertedInside = h.BlobLock.Held;

        var result = await h.Service().PushAsync(PushHarness.Push(WebV1, version: "1.0.0"), CancellationToken.None);

        result.Deduplicated.ShouldBeFalse();
        h.BlobLock.Locked.Single().BlobKey.ShouldBe(h.Packages.Rows.Single().BlobKey);
        h.BlobLock.Locked.Single().StoreId.ShouldBe(h.Packages.Rows.Single().StoreId);
        writtenInside.ShouldBeTrue();
        insertedInside.ShouldBeTrue();
    }

    [Fact]
    public async Task Push_ThatReusesAnExistingFile_StillLocksItAroundTheInsert()
    {
        var h = new PushHarness();

        await h.Service().PushAsync(PushHarness.Push(WebV1, packageId: "Acme.Web", version: "1.0.0"), CancellationToken.None);

        var insertedInside = false;

        h.Packages.BeforeInsert = _ => insertedInside = h.BlobLock.Held;

        await h.Service().PushAsync(PushHarness.Push(WebV1, packageId: "Acme.Api", version: "1.0.0"), CancellationToken.None);

        insertedInside.ShouldBeTrue("the file is only reused, but a delete could still remove it before the new row is committed");
        h.BlobLock.Locked.Count.ShouldBe(2);
    }
}
