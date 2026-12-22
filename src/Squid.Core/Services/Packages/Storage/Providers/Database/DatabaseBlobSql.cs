namespace Squid.Core.Services.Packages.Storage.Providers.Database;

/// <summary>The statements of the database store, in one place so the table and column names are spelled once. Parameters are named after what they carry.</summary>
internal static class DatabaseBlobSql
{
    /// <summary>The one advisory lock every publish and every removal takes. It is held for a few small statements (never while bytes stream), so writers of different blobs wait only briefly, and no two ever lock in different orders.</summary>
    public const int PublishLockClass = 0x504B4742;
    public const int PublishLockKey = 1;

    public const string AcquirePublishLock = "SELECT pg_advisory_xact_lock(@lock_class, @lock_key)";

    public const string StageContent = "INSERT INTO package_blob_content (id, size_bytes, chunk_count) VALUES (@id, 0, 0)";

    public const string InsertChunk = "INSERT INTO package_blob_chunk (content_id, ordinal, data) VALUES (@content_id, @ordinal, @data)";

    public const string FindPublishedContent = "SELECT id FROM package_blob_content WHERE sha256 = @sha256 AND id <> @id";

    public const string PublishContent = "UPDATE package_blob_content SET sha256 = @sha256, size_bytes = @size_bytes, chunk_count = @chunk_count WHERE id = @id";

    public const string DeleteContent = "DELETE FROM package_blob_content WHERE id = @id";

    public const string DeleteContentIfUnreferenced = "DELETE FROM package_blob_content c WHERE c.id = @id AND NOT EXISTS (SELECT 1 FROM package_blob b WHERE b.content_id = c.id)";

    public const string FindKeyContent = "SELECT content_id FROM package_blob WHERE store_namespace = @store_namespace AND key = @key";

    public const string UpsertKey = """
        INSERT INTO package_blob (store_namespace, key, content_id, size_bytes) VALUES (@store_namespace, @key, @content_id, @size_bytes)
        ON CONFLICT (store_namespace, key) DO UPDATE SET content_id = EXCLUDED.content_id, size_bytes = EXCLUDED.size_bytes, last_modified_date = now()
        """;

    public const string DeleteKey = "DELETE FROM package_blob WHERE store_namespace = @store_namespace AND key = @key RETURNING content_id";

    public const string KeyExists = "SELECT EXISTS (SELECT 1 FROM package_blob WHERE store_namespace = @store_namespace AND key = @key)";

    public const string FindKeyForRead = """
        SELECT c.id, c.size_bytes, c.chunk_count FROM package_blob b JOIN package_blob_content c ON c.id = b.content_id
        WHERE b.store_namespace = @store_namespace AND b.key = @key
        """;

    public const string ReadChunk = "SELECT data FROM package_blob_chunk WHERE content_id = @content_id AND ordinal = @ordinal";

    public const string ListKeys = "SELECT key FROM package_blob WHERE store_namespace = @store_namespace AND starts_with(key, @prefix)";
}
