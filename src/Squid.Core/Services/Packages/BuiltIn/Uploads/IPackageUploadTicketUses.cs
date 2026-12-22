using Squid.Message.Models.BuiltInPackages;

namespace Squid.Core.Services.Packages.BuiltIn.Uploads;

/// <summary>
/// The upload tickets an upload took. A ticket is taken once, by the upload that is storing its file; an upload that fails gives it back (failed,
/// with why), so the same file can be sent again while the ticket lives, and one that stored its file keeps it for good (uploaded, with what was
/// stored). Every write commits at once on a connection of its own, so two uploads on two pods cannot both take a ticket.
/// </summary>
public interface IPackageUploadTicketUses : IScopedDependency
{
    /// <summary>Takes the ticket for an upload; false when another upload took it first (and stored its file, or is still storing it).</summary>
    Task<bool> TryTakeAsync(PackageUploadTicketPayload ticket, CancellationToken ct);

    /// <summary>Keeps the ticket taken for good: its file is stored as <paramref name="stored"/>.</summary>
    Task FinishAsync(PackageUploadTicketPayload ticket, BuiltInPackageVersionDto stored, CancellationToken ct);

    /// <summary>Gives back a ticket whose upload failed, with why, so the file can be sent again while the ticket lives.</summary>
    Task ReleaseAsync(PackageUploadTicketPayload ticket, string error, CancellationToken ct);

    /// <summary>
    /// Records why an upload was refused before it took the ticket (failed, with why), so its status can explain it; the ticket stays usable. A
    /// stored or running upload is left as it is.
    /// </summary>
    Task RecordRefusalAsync(PackageUploadTicketPayload ticket, string error, CancellationToken ct);
}
