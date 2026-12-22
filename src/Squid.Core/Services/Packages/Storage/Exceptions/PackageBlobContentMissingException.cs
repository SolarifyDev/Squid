namespace Squid.Core.Services.Packages.Storage.Exceptions;

/// <summary>A blob's key is there but its chunks are not, or are not the size they were written with: the stored copy is damaged.</summary>
public sealed class PackageBlobContentMissingException(string contentId, int ordinal, string reason) : InvalidOperationException($"Stored content {contentId} is damaged at chunk {ordinal}: {reason}")
{
    public string ContentId { get; } = contentId;

    public int Ordinal { get; } = ordinal;

    public string Reason { get; } = reason;
}
