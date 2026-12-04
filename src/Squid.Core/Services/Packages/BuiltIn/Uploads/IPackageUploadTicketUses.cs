using Squid.Message.Models.BuiltInPackages;

namespace Squid.Core.Services.Packages.BuiltIn.Uploads;

/// <summary>
/// The upload tickets an upload took. A ticket is taken once, by the upload that is storing its file; an upload that fails gives it back, so the
/// same file can be sent again while the ticket lives, and one that stored its file keeps it for good. Every write commits at once on a connection
/// of its own, so two uploads on two pods cannot both take a ticket.
/// </summary>
public interface IPackageUploadTicketUses : IScopedDependency
{
    /// <summary>Takes the ticket for an upload; false when another upload took it first (and stored its file, or is still storing it).</summary>
    Task<bool> TryTakeAsync(PackageUploadTicketPayload ticket, CancellationToken ct);

    /// <summary>Keeps the ticket taken for good: its file is stored.</summary>
    Task FinishAsync(PackageUploadTicketPayload ticket, CancellationToken ct);

    /// <summary>Gives back a ticket whose upload failed, so the file can be sent again while the ticket lives.</summary>
    Task ReleaseAsync(PackageUploadTicketPayload ticket, CancellationToken ct);
}
