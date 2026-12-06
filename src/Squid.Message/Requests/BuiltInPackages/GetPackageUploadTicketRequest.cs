using Squid.Message.Attributes;
using Squid.Message.Models.BuiltInPackages;
using Squid.Message.Response;

namespace Squid.Message.Requests.BuiltInPackages;

/// <summary>
/// A package upload ticket's status, by its public id (<c>ticketId</c> of the ticket's answer), for the person it was issued to: pending, uploaded
/// (with the stored version, size and SHA-256) or failed (with why). Anyone else is answered not found.
/// </summary>
[MessageSummary("Get a package upload ticket's status: pending, uploaded (with the stored version) or failed.")]
public class GetPackageUploadTicketRequest : IRequest
{
    public string TicketId { get; set; }
}

public class GetPackageUploadTicketResponse : SquidResponse<PackageUploadTicketStatusDto>
{
}
