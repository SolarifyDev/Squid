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
    /// the size and the SHA-256. Writes nothing: the space must have its built-in feed and the file must fit its limit, or nothing is issued.
    /// </summary>
    Task<PackageUploadTicketDto> IssueAsync(CreatePackageUploadTicketCommand command, CancellationToken ct);
}

internal sealed class PackageUploadTicketIssuer(PackageUploadTicketCodec codec, IBuiltInPackageCatalog catalog, PackageUploadUrls urls, ICurrentUser currentUser, IRequestProvenanceAccessor provenance, TimeProvider time = null) : IPackageUploadTicketIssuer
{
    public async Task<PackageUploadTicketDto> IssueAsync(CreatePackageUploadTicketCommand command, CancellationToken ct)
    {
        var packageId = BuiltInPackageIds.Resolve(command.PackageId, null);

        EnsureWithinLimit(command.SizeBytes);

        await catalog.GetFeedAsync(command.SpaceId, ct).ConfigureAwait(false);

        var payload = BuildPayload(command, packageId);

        return BuildTicket(codec.Issue(payload), payload);
    }

    private static void EnsureWithinLimit(long sizeBytes)
    {
        if (sizeBytes > BuiltInFeed.MaxPackageSizeBytes)
            throw new PackageTooLargeException(BuiltInFeed.MaxPackageSizeBytes);
    }

    private PackageUploadTicketPayload BuildPayload(CreatePackageUploadTicketCommand command, string packageId)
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
            SizeBytes = command.SizeBytes,
            Sha256 = command.Sha256.Trim().ToLowerInvariant(),
            ExpiresAt = (time ?? TimeProvider.System).GetUtcNow().Add(PackageUploadTicketCodec.Lifetime).ToUnixTimeSeconds()
        };
    }

    private PackageUploadTicketDto BuildTicket(string ticket, PackageUploadTicketPayload payload)
    {
        var uploadUrl = urls.For(ticket);

        return new PackageUploadTicketDto { UploadUrl = uploadUrl, PageUrl = urls.PageFor(ticket), Method = PackageUploadUrls.Method, Curl = PackageUploadUrls.CurlFor(uploadUrl), ExpiresAt = DateTimeOffset.FromUnixTimeSeconds(payload.ExpiresAt), Warning = urls.Warning() };
    }
}
