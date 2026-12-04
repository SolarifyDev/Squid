using System.Text.Json.Serialization;
using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Response;

namespace Squid.Message.Commands.BuiltInPackages;

/// <summary>
/// Stores a file uploaded with a one-time upload ticket (<see cref="CreatePackageUploadTicketCommand"/>), as a push of the package and version
/// the ticket names, on behalf of the caller the ticket was issued to. Sent only by the upload endpoint, which authenticates the ticket itself.
/// </summary>
[RequiresPermission(Permission.FeedEdit)]
[SpaceLevelResource("feeds and packages are space-level infrastructure")]
[MessageSummary("Upload a package file to the built-in feed with a one-time upload ticket.")]
[NotPlannable("its body is the package stream, which a plan cannot hash and send again")]
[ChangeRisk(ChangeRisk.Medium)]
public class UploadPackageWithTicketCommand : ICommand, ISpaceScoped
{
    public int SpaceId { get; set; }
    int? ISpaceScoped.SpaceId => SpaceId;

    [SecretField]
    public string Ticket { get; set; }

    /// <summary>The size the client announced, when it did; one other than the ticket's is refused before any byte is read.</summary>
    public long? DeclaredSizeBytes { get; set; }

    [JsonIgnore]
    public Stream Content { get; set; }
}

public class UploadPackageWithTicketResponse : SquidResponse<PushBuiltInPackageResponseData>
{
}
