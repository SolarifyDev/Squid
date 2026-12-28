using Squid.Core.Services.Packages.BuiltIn.Exceptions;
using Squid.Message.Commands.BuiltInPackages;
using Squid.Message.Models.BuiltInPackages;

namespace Squid.Core.Services.Packages.BuiltIn;

public interface IBuiltInPackagePushService : IScopedDependency
{
    /// <summary>
    /// Stores the pushed archive in the feed's package store and indexes it as a new version. When the package's latest version already holds the same
    /// content (the same files, however they are packed), returns that version (<c>Deduplicated</c>) and stores nothing, takes no version number. Every refusal is a specific exception.
    /// </summary>
    Task<PushBuiltInPackageResponseData> PushAsync(PushBuiltInPackageCommand command, CancellationToken ct);

    /// <summary>
    /// The same push, for a version uploaded through an app: a new version is recorded as uploaded there (<see cref="BuiltInPackageRecorder.AppSource"/>), whatever the command says, which is what lets
    /// its uploader take it back. No request can claim it.
    /// </summary>
    Task<PushBuiltInPackageResponseData> PushAppVersionAsync(PushBuiltInPackageCommand command, CancellationToken ct);

    /// <summary>The same push, for what Squid itself fetched: a new version is recorded with this origin instead of as something somebody sent. For an app (<paramref name="throughApp"/>) it can be taken back as an uploaded one can. No request can claim it.</summary>
    Task<PushBuiltInPackageResponseData> PushSourceAsync(PushBuiltInPackageCommand command, PackageOrigin origin, bool throughApp, CancellationToken ct);
}

// Flat pipeline: each step enriches _ctx or throws its own exception; a push whose content the latest version already holds leaves through
// PackageContentUnchangedException, which is caught here and answered as a success.
internal sealed partial class BuiltInPackagePushService(IBuiltInPackageCatalog catalog, IBuiltInUploadAcceptor acceptor, IBuiltInVersionResolver versions, IBuiltInBlobWriter blobs, IBuiltInPackageRecorder recorder, IBuiltInBlobLock blobLock) : IBuiltInPackagePushService
{
    private PushContext _ctx;

    public Task<PushBuiltInPackageResponseData> PushAsync(PushBuiltInPackageCommand command, CancellationToken ct) => PushAsync(new PushContext(command), ct);

    public Task<PushBuiltInPackageResponseData> PushAppVersionAsync(PushBuiltInPackageCommand command, CancellationToken ct) => PushAsync(new PushContext(command) { ThroughApp = true }, ct);

    public Task<PushBuiltInPackageResponseData> PushSourceAsync(PushBuiltInPackageCommand command, PackageOrigin origin, bool throughApp, CancellationToken ct) => PushAsync(new PushContext(command) { Origin = origin, ThroughApp = throughApp }, ct);

    private async Task<PushBuiltInPackageResponseData> PushAsync(PushContext context, CancellationToken ct)
    {
        _ctx = context;

        try
        {
            await LoadFeedAsync(ct);
            ResolvePackageId();
            await AcceptUploadAsync(ct);
            await UseCanonicalPackageIdAsync(ct);
            await EnsureNotDuplicateOfLatestAsync(ct);
            await WriteUnderAnAvailableVersionAsync(ct);

            return BuildResponse(_ctx.Recorded, deduplicated: false);
        }
        catch (PackageContentUnchangedException unchanged)
        {
            return BuildResponse(unchanged.Existing, deduplicated: true);
        }
        finally
        {
            DeleteStagedFile();
        }
    }
}
