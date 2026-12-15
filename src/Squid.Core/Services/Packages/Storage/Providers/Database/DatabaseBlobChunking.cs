namespace Squid.Core.Services.Packages.Storage.Providers.Database;

/// <summary>How a blob's bytes are cut into chunks: every chunk is <see cref="ChunkSize"/> long except the last, which holds what is left. An empty blob has no chunks.</summary>
public static class DatabaseBlobChunking
{
    /// <summary>Big enough that a package of hundreds of megabytes is a few hundred rows, small enough that one chunk is a small, bounded buffer.</summary>
    public const int ChunkSize = 2 * 1024 * 1024;

    public static int ChunkCount(long sizeBytes) => (int)((sizeBytes + ChunkSize - 1) / ChunkSize);

    /// <summary>The length chunk <paramref name="ordinal"/> must have in a blob of <paramref name="sizeBytes"/>; 0 for an ordinal beyond the last chunk.</summary>
    public static int ChunkLength(long sizeBytes, int ordinal)
    {
        var remaining = sizeBytes - (long)ordinal * ChunkSize;

        return (int)Math.Clamp(remaining, 0, ChunkSize);
    }
}
