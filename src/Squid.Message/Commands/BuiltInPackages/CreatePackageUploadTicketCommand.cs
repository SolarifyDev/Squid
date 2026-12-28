using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Enums.BuiltInPackages;
using Squid.Message.Response;

namespace Squid.Message.Commands.BuiltInPackages;

/// <summary>What a request for a one-time upload URL says about the file: its size and SHA-256, both or, in page mode, neither.</summary>
public interface INamesUploadedFile
{
    long? SizeBytes { get; }

    string Sha256 { get; }

    PackageUploadMode Mode { get; }
}

/// <summary>
/// Issues a one-time upload URL for one file: the package id, version, size and SHA-256 named here, uploaded by the caller (or a shell it runs)
/// to Squid's own origin without an API key. The ticket in the URL is signed, bound to the caller, the space and every value named here, lives
/// ten minutes and stores one package version at most. Issuing it stores nothing but the ticket's own record (its status, read by
/// <c>GetPackageUploadTicketRequest</c>); the upload is checked exactly like a push. In page mode (<see cref="Mode"/>) size and SHA-256 may be left
/// out: the upload page measures the file the person who asked chooses and declares both with the upload, which must then match them
/// and come from that person's signed-in session.
/// </summary>
[RequiresPermission(Permission.FeedEdit)]
[SpaceLevelResource("feeds and packages are space-level infrastructure")]
[MessageSummary("Get a one-time URL to upload one package file of a given size and SHA-256 to the built-in feed.")]
[NotPlannable("its answer is a one-time upload URL, which only a direct call hands back")]
[ChangeRisk(ChangeRisk.Low)]
public class CreatePackageUploadTicketCommand : ICommand, ISpaceScoped, INamesUploadedFile
{
    public int SpaceId { get; set; }
    int? ISpaceScoped.SpaceId => SpaceId;

    public string PackageId { get; set; }

    /// <summary>Optional: taken from the package's version rule when absent, as for a push.</summary>
    public string Version { get; set; }

    /// <summary>The exact size of the file in bytes; an upload of any other size is refused. Optional in page mode (with <see cref="Sha256"/>).</summary>
    public long? SizeBytes { get; set; }

    /// <summary>The SHA-256 of the file, 64 hex characters; an upload of any other content is refused. Optional in page mode (with <see cref="SizeBytes"/>).</summary>
    public string Sha256 { get; set; }

    /// <summary>Curl (default): the caller names the file. Page: for a caller without a shell, a person chooses the file on the upload page.</summary>
    public PackageUploadMode Mode { get; set; }
}

public class CreatePackageUploadTicketResponse : SquidResponse<PackageUploadTicketDto>
{
}

public class PackageUploadTicketDto
{
    /// <summary>The ticket's public id (not a credential): read its status with it, or wait for its upload (<c>squid_wait_upload</c>).</summary>
    public string TicketId { get; set; }

    public PackageUploadMode Mode { get; set; }

    /// <summary>The one-time URL to send the file to, as the raw request body (not multipart).</summary>
    public string UploadUrl { get; set; }

    /// <summary>
    /// The page a person opens to choose the file and upload it with this ticket, for a caller that cannot run the curl (no shell). Absolute when
    /// Squid knows its address; otherwise only the path, to open on Squid (see <see cref="Warning"/>). As sensitive as <see cref="UploadUrl"/>.
    /// </summary>
    public string PageUrl { get; set; }

    public string Method { get; set; }

    /// <summary>Headers the upload needs; none beyond the body today.</summary>
    public Dictionary<string, string> Headers { get; set; } = new();

    /// <summary>A ready command that uploads the file with curl; replace <c>&lt;file&gt;</c> with its path. Null for a page-mode ticket that names no file.</summary>
    public string Curl { get; set; }

    public DateTimeOffset ExpiresAt { get; set; }

    /// <summary>Set when the URL may not reach Squid as clients see it (no external URL configured, a plain-HTTP request); null otherwise.</summary>
    public string Warning { get; set; }
}
