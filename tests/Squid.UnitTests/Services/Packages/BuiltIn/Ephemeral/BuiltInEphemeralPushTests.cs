using System.IO;
using System.Linq;
using Squid.Core.Services.Packages.BuiltIn;
using Squid.Core.Services.Packages.BuiltIn.Exceptions;

namespace Squid.UnitTests.Services.Packages.BuiltIn.Ephemeral;

/// <summary>The push side of ephemeral uploads, over the in-memory push harness: the flag, how it meets deduplication and replace, and restoring a removed file.</summary>
[Collection("BuiltInStaging")]
public class BuiltInEphemeralPushTests
{
    private static readonly byte[] WebV1 = TestArchives.Zip(("index.html", "one"));
    private static readonly byte[] WebV2 = TestArchives.Zip(("index.html", "two"));

    private readonly PushHarness _h = new();

    private Task<Squid.Message.Commands.BuiltInPackages.PushBuiltInPackageResponseData> PushAsync(byte[] bytes, string version = null, bool deleteAfterDeploy = false, bool replace = false)
    {
        return _h.Service().PushAsync(PushHarness.Push(bytes, version: version, deleteAfterDeploy: deleteAfterDeploy, replace: replace), CancellationToken.None);
    }

    private void RemoveFile(string version) => _h.Packages.Rows.Single(r => r.Version == version).BlobDeletedDate = DateTimeOffset.UtcNow;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Push_RecordsTheFlagOnTheVersion_AndKeepIsTheDefault(bool deleteAfterDeploy)
    {
        var result = await PushAsync(WebV1, "1.0.0", deleteAfterDeploy);

        _h.Packages.Rows.Single().DeleteAfterDeploy.ShouldBe(deleteAfterDeploy);
        result.Package.DeleteAfterDeploy.ShouldBe(deleteAfterDeploy);
        result.Package.BlobDeletedDate.ShouldBeNull();
    }

    [Fact]
    public void Command_DefaultsToKeep()
    {
        new Squid.Message.Commands.BuiltInPackages.PushBuiltInPackageCommand().DeleteAfterDeploy.ShouldBeFalse("an upload without the flag must behave exactly as before: kept");
    }

    [Fact]
    public async Task EphemeralPush_OfTheContentAKeptLatestHolds_ReturnsTheKeptVersion_Unchanged()
    {
        await PushAsync(WebV1, "1.0.0");

        var result = await PushAsync(WebV1, deleteAfterDeploy: true);

        result.Deduplicated.ShouldBeTrue();
        result.Package.DeleteAfterDeploy.ShouldBeFalse("an ephemeral push must never turn a kept version into an ephemeral one");
        _h.Packages.Rows.Single().DeleteAfterDeploy.ShouldBeFalse();
    }

    [Fact]
    public async Task KeptPush_OfTheContentAnEphemeralLatestHolds_MakesItAKeptVersion()
    {
        await PushAsync(WebV1, "1.0.0", deleteAfterDeploy: true);

        var result = await PushAsync(WebV1);

        result.Deduplicated.ShouldBeTrue();
        result.Package.DeleteAfterDeploy.ShouldBeFalse();
        _h.Packages.Rows.Single().DeleteAfterDeploy.ShouldBeFalse("someone asked to keep these files");
    }

    [Fact]
    public async Task EphemeralPush_OfTheContentAnEphemeralLatestHolds_StaysEphemeral()
    {
        await PushAsync(WebV1, "1.0.0", deleteAfterDeploy: true);

        var result = await PushAsync(WebV1, deleteAfterDeploy: true);

        result.Deduplicated.ShouldBeTrue();
        _h.Packages.Rows.Single().DeleteAfterDeploy.ShouldBeTrue();
    }

    [Fact]
    public async Task Push_OfTheSameContentUnderARemovedVersion_RestoresItsFile_UnderTheSameRow()
    {
        var first = await PushAsync(WebV1, "1.0.0", deleteAfterDeploy: true);

        RemoveFile("1.0.0");
        _h.Usage.Selected.Add(("acme.web", "1.0.0"));
        _h.Blobs.Blobs.Clear();

        var result = await PushAsync(WebV1, "1.0.0", deleteAfterDeploy: true);

        result.Restored.ShouldBeTrue();
        result.Replaced.ShouldBeFalse();
        result.Deduplicated.ShouldBeFalse();
        result.Package.Id.ShouldBe(first.Package.Id, "a restore writes the file back under the version the releases recorded");
        _h.Packages.Rows.Single().BlobDeletedDate.ShouldBeNull();
        _h.Packages.Restores.ShouldBe(1);
        _h.Blobs.Blobs.Values.Single().ShouldBe(WebV1);
    }

    [Fact]
    public async Task Push_OfOtherContentUnderARemovedVersion_IsRefused_AndTheRowStaysAsItWas()
    {
        await PushAsync(WebV1, "1.0.0", deleteAfterDeploy: true);

        RemoveFile("1.0.0");

        await Should.ThrowAsync<PackageVersionAlreadyExistsException>(() => PushAsync(WebV2, "1.0.0"));

        _h.Packages.Rows.Single().BlobDeletedDate.ShouldNotBeNull();
        _h.Packages.Restores.ShouldBe(0);
    }

    [Fact]
    public async Task Replace_OfOtherContentUnderARemovedVersionAReleaseSelects_IsRefused()
    {
        await PushAsync(WebV1, "1.0.0", deleteAfterDeploy: true);

        RemoveFile("1.0.0");
        _h.Usage.Selected.Add(("acme.web", "1.0.0"));

        await Should.ThrowAsync<PackageVersionInUseException>(() => PushAsync(WebV2, "1.0.0", replace: true));
    }

    [Fact]
    public async Task UnnamedPush_OfTheContentARemovedLatestHeld_IsNotDeduplicatedAgainstIt()
    {
        await PushAsync(WebV1, "1.0.0", deleteAfterDeploy: true);

        RemoveFile("1.0.0");

        var result = await PushAsync(WebV1, deleteAfterDeploy: true);

        result.Deduplicated.ShouldBeFalse("a version without a file cannot be the answer to a push");
        result.Package.BlobDeletedDate.ShouldBeNull();
    }

    [Fact]
    public async Task Replace_TakesTheFlagOfTheNewPush()
    {
        await PushAsync(WebV1, "1.0.0", deleteAfterDeploy: true);

        await PushAsync(WebV2, "1.0.0", deleteAfterDeploy: false, replace: true);

        _h.Packages.Rows.Single().DeleteAfterDeploy.ShouldBeFalse();
    }

    [Fact]
    public void Restores_NeedsARemovedFile_AndTheSameFingerprint()
    {
        var removed = new Squid.Core.Persistence.Entities.Deployments.BuiltInPackage { ContentFingerprint = "fp", BlobDeletedDate = DateTimeOffset.UtcNow };

        BuiltInPackageRecorder.Restores(removed, "fp").ShouldBeTrue();
        BuiltInPackageRecorder.Restores(removed, "other").ShouldBeFalse();
        BuiltInPackageRecorder.Restores(new Squid.Core.Persistence.Entities.Deployments.BuiltInPackage { ContentFingerprint = "fp" }, "fp").ShouldBeFalse("a stored version is replaced, not restored");
        BuiltInPackageRecorder.Restores(new Squid.Core.Persistence.Entities.Deployments.BuiltInPackage { BlobDeletedDate = DateTimeOffset.UtcNow }, null).ShouldBeFalse("a row without a fingerprint never matches");
        BuiltInPackageRecorder.Restores(null, "fp").ShouldBeFalse();
    }
}
