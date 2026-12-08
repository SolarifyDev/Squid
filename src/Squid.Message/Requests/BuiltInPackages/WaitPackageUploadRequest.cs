using Squid.Message.Attributes;
using Squid.Message.Models.BuiltInPackages;
using Squid.Message.Response;

namespace Squid.Message.Requests.BuiltInPackages;

/// <summary>
/// A bounded long poll of one package upload ticket of the caller's: answers as soon as its file is stored, its upload fails or starts, or it
/// expires; otherwise after <see cref="WaitSeconds"/>, with its status (<see cref="GetPackageUploadTicketRequest"/>). Anyone else's ticket is not found.
/// </summary>
[MessageSummary("Wait until a package upload ticket's file is stored, fails or expires, then get its status.")]
public class WaitPackageUploadRequest : IRequest
{
    public const int DefaultWaitSeconds = 20;

    public const int MinWaitSeconds = 1;

    public const int MaxWaitSeconds = 25;

    public string TicketId { get; set; }

    /// <summary>The longest wait, in seconds (1–25).</summary>
    public int WaitSeconds { get; set; } = DefaultWaitSeconds;
}

public class WaitPackageUploadResponse : SquidResponse<PackageUploadTicketStatusDto>
{
}
