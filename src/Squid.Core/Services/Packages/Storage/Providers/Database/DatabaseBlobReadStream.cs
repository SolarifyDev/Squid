using Npgsql;
using Squid.Core.Services.Packages.Storage.Exceptions;

namespace Squid.Core.Services.Packages.Storage.Providers.Database;

/// <summary>
/// Reads one blob a chunk at a time, so at most one chunk is in memory. It owns a connection and a repeatable-read transaction: the blob is read as it was
/// when it was opened, even when the key is overwritten or deleted meanwhile (the removal of the old content cannot reach a reader's snapshot).
/// </summary>
internal sealed class DatabaseBlobReadStream(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid contentId, long length) : Stream
{
    private byte[] _chunk = [];
    private int _chunkOffset;
    private int _nextOrdinal;
    private long _position;

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => length;

    public override long Position
    {
        get => _position;
        set => throw new NotSupportedException();
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
    {
        if (buffer.IsEmpty) return 0;

        if (_chunkOffset == _chunk.Length && !await LoadNextChunkAsync(ct).ConfigureAwait(false)) return 0;

        var count = Math.Min(buffer.Length, _chunk.Length - _chunkOffset);

        _chunk.AsMemory(_chunkOffset, count).CopyTo(buffer);

        _chunkOffset += count;
        _position += count;

        return count;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) => ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();

    // Sync-over-async: the callers of a package stream are async; this only serves code that insists on the synchronous Stream API.
    public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override async ValueTask DisposeAsync()
    {
        await transaction.DisposeAsync().ConfigureAwait(false);
        await connection.DisposeAsync().ConfigureAwait(false);

        await base.DisposeAsync().ConfigureAwait(false);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            transaction.Dispose();
            connection.Dispose();
        }

        base.Dispose(disposing);
    }

    private async Task<bool> LoadNextChunkAsync(CancellationToken ct)
    {
        var expected = DatabaseBlobChunking.ChunkLength(length, _nextOrdinal);

        if (expected == 0) return false;

        _chunk = await ReadChunkAsync(_nextOrdinal, ct).ConfigureAwait(false);

        if (_chunk.Length != expected)
            throw new PackageBlobContentMissingException(contentId.ToString(), _nextOrdinal, $"it holds {_chunk.Length} bytes but {expected} were written");

        _chunkOffset = 0;
        _nextOrdinal++;

        return true;
    }

    private async Task<byte[]> ReadChunkAsync(int ordinal, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(DatabaseBlobSql.ReadChunk, connection, transaction);

        command.Parameters.AddWithValue("content_id", contentId);
        command.Parameters.AddWithValue("ordinal", ordinal);

        return await command.ExecuteScalarAsync(ct).ConfigureAwait(false) as byte[] ?? throw new PackageBlobContentMissingException(contentId.ToString(), ordinal, "the chunk is missing");
    }
}
