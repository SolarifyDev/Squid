using Squid.Message.Models.BuiltInPackages;

namespace Squid.Core.Services.Packages.BuiltIn.Uploads;

/// <summary>The record of each issued package upload ticket, which its uploads update (<see cref="IPackageUploadTicketUses"/>): what its status reads.</summary>
public interface IPackageUploadTicketRecords : IScopedDependency
{
    /// <summary>Records a ticket just issued, as pending.</summary>
    Task RecordIssuedAsync(PackageUploadTicketPayload ticket, CancellationToken ct);

    /// <summary>The status of the ticket with this public id, when it was issued to <paramref name="userId"/>; null otherwise.</summary>
    Task<PackageUploadTicketStatusDto> GetAsync(string ticketId, int userId, CancellationToken ct);
}
