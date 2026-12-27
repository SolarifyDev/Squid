using System.Security.Cryptography;
using Squid.Core.Services.Identity;
using Squid.Core.Services.Packages.BuiltIn.Exceptions;
using Squid.Message.Commands.BuiltInPackages;
using Squid.Message.Constants;
using Squid.Message.Models.BuiltInPackages;

namespace Squid.Core.Services.Packages.BuiltIn.Uploads;

public interface IPackageUploadTicketIssuer : IScopedDependency
{
    /// <summary>
    /// A one-time upload URL for the file the command names, bound to the caller (user, API key, origin), the space, the package id, the version,
    /// the size and the SHA-256; in page mode without size and SHA-256, bound to the mode and the largest file the feed takes instead. Writes only
    /// the ticket's record (pending): the space must have its built-in feed and the file must fit its limit, or nothing is issued.
    /// </summary>
    Task<PackageUploadTicketDto> IssueAsync(CreatePackageUploadTicketCommand command, CancellationToken ct);

    /// <summary>The same ticket for an app's own package, bound to the app too: it is worth nothing without what uploading to that app needs (<see cref="ITicketedPackageUploader.UploadForAppAsync"/>).</summary>
    Task<PackageUploadTicketDto> IssueForAppAsync(CreatePackageUploadTicketCommand command, int projectId, CancellationToken ct);
}

internal sealed class PackageUploadTicketIssuer(PackageUploadTicketCodec codec, IBuiltInPackageCatalog catalog, IPackageUploadTicketRecords records, PackageUploadUrls urls, ICurrentUser currentUser, IRequestProvenanceAccessor provenance, TimeProvider time = null) : IPackageUploadTicketIssuer
{
    public Task<PackageUploadTicketDto> IssueAsync(CreatePackageUploadTicketCommand command, CancellationToken ct) => IssueForAppAsync(command, 0, ct);

    public async Task<PackageUploadTicketDto> IssueForAppAsync(CreatePackageUploadTicketCommand command, int projectId, CancellationToken ct)
    {
        var packageId = BuiltInPackageIds.Resolve(command.PackageId, null);

        EnsureWithinLimit(command.SizeBytes);

        await catalog.GetFeedAsync(command.SpaceId, ct).ConfigureAwait(false);

        var payload = BuildPayload(command, packageId, projectId);

        await records.RecordIssuedAsync(payload, ct).ConfigureAwait(false);

        return BuildTicket(codec.Issue(payload), payload);
    }

    private static void EnsureWithinLimit(long? sizeBytes)
    {
        if (sizeBytes > BuiltInFeed.MaxPackageSizeBytes)
            throw new PackageTooLargeException(BuiltInFeed.MaxPackageSizeBytes);
    }

    private PackageUploadTicketPayload BuildPayload(CreatePackageUploadTicketCommand command, string packageId, int projectId)
    {
        var caller = provenance.Current;

        return new PackageUploadTicketPayload
        {
            Id = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant(),
            UserId = currentUser.Id ?? throw new PackageUploadTicketInvalidException(),
            ApiKeyId = caller.ApiKeyId,
            Origin = caller.Origin,
            SpaceId = command.SpaceId,
            PackageId = packageId,
            PackageVersion = string.IsNullOrWhiteSpace(command.Version) ? null : command.Version.Trim(),
            SizeBytes = command.SizeBytes ?? 0,
            Sha256 = NamesFile(command) ? command.Sha256.Trim().ToLowerInvariant() : null,
            ExpiresAt = (time ?? TimeProvider.System).GetUtcNow().Add(PackageUploadTicketCodec.Lifetime).ToUnixTimeSeconds(),
            Mode = command.Mode,
            MaxSizeBytes = NamesFile(command) ? 0 : BuiltInFeed.MaxPackageSizeBytes,
            ProjectId = projectId
        };
    }

    // Curl always names the file (the validator requires it); page mode names it only when the caller gave its size and SHA-256.
    private static bool NamesFile(CreatePackageUploadTicketCommand command) => !string.IsNullOrWhiteSpace(command.Sha256);

    // A ticket that names no file has no curl: the page declares the file it sends.
    private PackageUploadTicketDto BuildTicket(string ticket, PackageUploadTicketPayload payload)
    {
        var uploadUrl = urls.For(ticket);
        var curl = payload.BindsFile ? PackageUploadUrls.CurlFor(uploadUrl) : null;

        return new PackageUploadTicketDto { TicketId = payload.Id, Mode = payload.Mode, UploadUrl = uploadUrl, PageUrl = urls.PageFor(ticket), Method = PackageUploadUrls.Method, Curl = curl, ExpiresAt = DateTimeOffset.FromUnixTimeSeconds(payload.ExpiresAt), Warning = urls.Warning() };
    }
}
