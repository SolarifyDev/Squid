using System.Security.Cryptography;
using Npgsql;
using NpgsqlTypes;

namespace Squid.Core.Services.Packages.Storage.Providers.Database;

/// <summary>
/// One write of one blob. Everything happens in one transaction: the chunks are staged under a fresh content row (invisible to every other session until
/// commit, and gone on a rollback or a crash), then, under the publish lock, the content is either kept (new bytes) or dropped in favour of the identical
/// content already stored, the key is pointed at it, and the content the key used to have is removed if nothing else uses it.
/// </summary>
internal sealed class DatabaseBlobWriter(string connectionString, string storeNamespace, string key, Stream content)
{
    private readonly WriteContext _ctx = new();

    public async Task RunAsync(CancellationToken ct)
    {
        await using var connection = new NpgsqlConnection(connectionString);

        await connection.OpenAsync(ct).ConfigureAwait(false);

        await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);

        _ctx.Connection = connection;
        _ctx.Transaction = transaction;

        await StageContentAsync(ct).ConfigureAwait(false);
        await StreamChunksAsync(ct).ConfigureAwait(false);
        await AcquirePublishLockAsync(ct).ConfigureAwait(false);
        await ResolveContentAsync(ct).ConfigureAwait(false);
        await PointKeyAtContentAsync(ct).ConfigureAwait(false);
        await RemoveReplacedContentAsync(ct).ConfigureAwait(false);

        await transaction.CommitAsync(ct).ConfigureAwait(false);
    }

    private async Task StageContentAsync(CancellationToken ct)
    {
        _ctx.StagedId = Guid.NewGuid();

        await using var command = NewCommand(DatabaseBlobSql.StageContent);

        command.Parameters.AddWithValue("id", _ctx.StagedId);

        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private async Task StreamChunksAsync(CancellationToken ct)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        var buffer = new byte[DatabaseBlobChunking.ChunkSize];

        while (true)
        {
            var read = await content.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, ct).ConfigureAwait(false);

            if (read == 0) break;

            hash.AppendData(buffer, 0, read);

            await InsertChunkAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);

            _ctx.SizeBytes += read;
            _ctx.ChunkCount++;
        }

        _ctx.Sha256 = Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    private async Task InsertChunkAsync(ReadOnlyMemory<byte> chunk, CancellationToken ct)
    {
        await using var command = NewCommand(DatabaseBlobSql.InsertChunk);

        command.Parameters.AddWithValue("content_id", _ctx.StagedId);
        command.Parameters.AddWithValue("ordinal", _ctx.ChunkCount);
        command.Parameters.Add(new NpgsqlParameter("data", NpgsqlDbType.Bytea) { Value = chunk });

        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private async Task AcquirePublishLockAsync(CancellationToken ct) => await DatabaseBlobLock.AcquireAsync(_ctx.Connection, _ctx.Transaction, ct).ConfigureAwait(false);

    // Identical content that is already stored wins: the chunks just staged are dropped (they were never visible) and the key points at the stored copy.
    private async Task ResolveContentAsync(CancellationToken ct)
    {
        var existing = await FindPublishedContentAsync(ct).ConfigureAwait(false);

        if (existing == null)
        {
            await PublishStagedContentAsync(ct).ConfigureAwait(false);

            _ctx.ContentId = _ctx.StagedId;

            return;
        }

        await ExecuteAsync(DatabaseBlobSql.DeleteContent, ct, ("id", _ctx.StagedId)).ConfigureAwait(false);

        _ctx.ContentId = existing.Value;
    }

    private async Task<Guid?> FindPublishedContentAsync(CancellationToken ct)
    {
        await using var command = NewCommand(DatabaseBlobSql.FindPublishedContent);

        command.Parameters.AddWithValue("sha256", _ctx.Sha256);
        command.Parameters.AddWithValue("id", _ctx.StagedId);

        return await command.ExecuteScalarAsync(ct).ConfigureAwait(false) as Guid?;
    }

    private async Task PublishStagedContentAsync(CancellationToken ct)
    {
        await ExecuteAsync(DatabaseBlobSql.PublishContent, ct, ("sha256", _ctx.Sha256), ("size_bytes", _ctx.SizeBytes), ("chunk_count", _ctx.ChunkCount), ("id", _ctx.StagedId)).ConfigureAwait(false);
    }

    private async Task PointKeyAtContentAsync(CancellationToken ct)
    {
        await using var find = NewCommand(DatabaseBlobSql.FindKeyContent);

        find.Parameters.AddWithValue("store_namespace", storeNamespace);
        find.Parameters.AddWithValue("key", key);

        _ctx.ReplacedId = await find.ExecuteScalarAsync(ct).ConfigureAwait(false) as Guid?;

        await ExecuteAsync(DatabaseBlobSql.UpsertKey, ct, ("store_namespace", storeNamespace), ("key", key), ("content_id", _ctx.ContentId), ("size_bytes", _ctx.SizeBytes)).ConfigureAwait(false);
    }

    private async Task RemoveReplacedContentAsync(CancellationToken ct)
    {
        if (_ctx.ReplacedId == null || _ctx.ReplacedId == _ctx.ContentId) return;

        await ExecuteAsync(DatabaseBlobSql.DeleteContentIfUnreferenced, ct, ("id", _ctx.ReplacedId.Value)).ConfigureAwait(false);
    }

    private async Task ExecuteAsync(string sql, CancellationToken ct, params (string Name, object Value)[] parameters)
    {
        await using var command = NewCommand(sql);

        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value);

        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private NpgsqlCommand NewCommand(string sql) => new(sql, _ctx.Connection, _ctx.Transaction);

    private sealed class WriteContext
    {
        public NpgsqlConnection Connection { get; set; }
        public NpgsqlTransaction Transaction { get; set; }

        public Guid StagedId { get; set; }
        public long SizeBytes { get; set; }
        public int ChunkCount { get; set; }
        public string Sha256 { get; set; }

        public Guid ContentId { get; set; }
        public Guid? ReplacedId { get; set; }
    }
}
