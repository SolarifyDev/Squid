using Squid.Message.Enums.BuiltInPackages;

namespace Squid.Message.Models.BuiltInPackages;

/// <summary>A package upload ticket as the person it was issued to sees it: whether its file arrived, and what was stored. Never the ticket itself.</summary>
public class PackageUploadTicketStatusDto
{
    public string TicketId { get; set; }

    public int SpaceId { get; set; }

    public string PackageId { get; set; }

    public PackageUploadMode Mode { get; set; }

    public PackageUploadTicketState State { get; set; }

    /// <summary>True while an upload with the ticket is being received.</summary>
    public bool IsUploading { get; set; }

    /// <summary>Once uploaded, the version stored (picked by the package's version rule when the ticket named none); before, the version asked for, if any.</summary>
    public string Version { get; set; }

    /// <summary>Once uploaded, the stored file's size; before, the size the ticket names, if any.</summary>
    public long? SizeBytes { get; set; }

    /// <summary>Once uploaded, the stored file's SHA-256; before, the SHA-256 the ticket names, if any.</summary>
    public string Sha256 { get; set; }

    /// <summary>Why the last upload failed or was refused (state Failed), in Squid's words.</summary>
    public string Error { get; set; }

    public DateTimeOffset ExpiresAt { get; set; }

    /// <summary>True once the ticket can no longer be used and no file was stored: ask for a new one.</summary>
    public bool IsExpired { get; set; }

    public DateTimeOffset? UploadedDate { get; set; }

    /// <summary>When the last upload with the ticket started.</summary>
    public DateTimeOffset? UploadStartedDate { get; set; }
}
