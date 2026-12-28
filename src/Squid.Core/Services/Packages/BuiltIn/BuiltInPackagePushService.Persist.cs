using Squid.Core.Persistence.Entities.Deployments;
using Squid.Message.Commands.BuiltInPackages;
using Squid.Message.Models.BuiltInPackages;

namespace Squid.Core.Services.Packages.BuiltIn;

internal sealed partial class BuiltInPackagePushService
{
    // The file's lock is held from the look at the stored file to the commit of the row that points at it (one transaction), so a delete removing the same file
    // either finishes before the look, and the file is written again, or waits until the row is there and finds it referenced. A failed attempt rolls the row back with it.
    private async Task WriteBlobAndRecordVersionAsync(CancellationToken ct)
    {
        _ctx.Blob = await blobs.LocateAsync(_ctx.Feed, _ctx.Staged, _ctx.Format, ct).ConfigureAwait(false);

        await blobLock.RunAsync(_ctx.Blob.StoreId, _ctx.Blob.Key, async () =>
        {
            await WriteBlobAsync(ct).ConfigureAwait(false);
            await RecordVersionAsync(ct).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    private async Task WriteBlobAsync(CancellationToken ct)
    {
        _ctx.Blob = await blobs.WriteAsync(_ctx.Feed, _ctx.Staged, _ctx.Format, ct).ConfigureAwait(false);
    }

    private async Task RecordVersionAsync(CancellationToken ct)
    {
        var recording = new PackageRecording(_ctx.Feed, _ctx.PackageId, _ctx.Version, _ctx.Staged, _ctx.Format, _ctx.Inspection.ContentFingerprint, _ctx.Blob, Source(), _ctx.Replacing, _ctx.Facts, _ctx.Command.DeleteAfterDeploy, Origin(), _ctx.PublicValues);

        _ctx.Recorded = await recorder.RecordAsync(recording, ct).ConfigureAwait(false);
    }

    private PackageOrigin Origin() => _ctx.Origin == null ? PackageOrigins.OfUpload(_ctx.Command.GitSha, _ctx.Staged.Sha256) : _ctx.Origin with { Sha256 = _ctx.Staged.Sha256 };

    // Content written back into an old version makes nothing new, so it is not marked as something its uploader may take back.
    private string Source() => _ctx.ThroughApp && _ctx.Replacing == null ? BuiltInPackageRecorder.AppSource : _ctx.Command.Source.ToString().ToLowerInvariant();

    private PushBuiltInPackageResponseData BuildResponse(BuiltInPackage row, bool deduplicated)
    {
        var restored = !deduplicated && _ctx.Restoring;

        return new PushBuiltInPackageResponseData { Package = BuiltInPackageMapper.ToDto(row, withFacts: true), Deduplicated = deduplicated, Replaced = !deduplicated && !restored && _ctx.Replacing != null, Restored = restored };
    }

    // Runs in finally: a file that cannot be removed is logged, never allowed to replace the push's own outcome (or its exception) with an IO error.
    private void DeleteStagedFile()
    {
        if (_ctx?.Staged == null) return;

        try
        {
            File.Delete(_ctx.Staged.Path);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "[BuiltInFeed] Could not remove the staged upload {Path}", _ctx.Staged.Path);
        }
    }
}
