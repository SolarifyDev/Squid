using System.Security.Cryptography;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Squid.Core.Services.Packages.Storage;
using Squid.Core.Services.Packages.Storage.Exceptions;
using Squid.Core.Services.Packages.Storage.Providers.Database;
using Squid.Core.Settings.System;
using Squid.IntegrationTests.Helpers;
using Squid.Message.Models.PackageStorage;

namespace Squid.IntegrationTests.Services.Packages;

/// <summary>
/// Integration tier, real Postgres and the real migration: the database store's chunking, de-duplication, atomicity and concurrency, driven through
/// <see cref="DatabasePackageBlobStore"/> and <see cref="DatabasePackageBlobStoreProvider"/> themselves. The store is pointed at this class's own test database
/// (never the one in appsettings); each test uses its own namespace, and the base class truncates every table after a test.
/// </summary>
public class DatabasePackageBlobStoreIntegrationTests : IntegrationTestBase<DatabasePackageBlobStoreIntegrationTests>
{
    private const string DatabaseName = "squid_it_db_blob_store";
    private const int Chunk = DatabaseBlobChunking.ChunkSize;

    public DatabasePackageBlobStoreIntegrationTests() : base("DatabaseBlobStore", DatabaseName, RegisterIsolatedConnectionString)
    {
    }

    /// <summary>The connection string of this class's test database, the same one <see cref="TestBase"/> migrates; the seam test registers it as the app's.</summary>
    internal static string IsolatedConnectionString(IConfiguration configuration, string logicalDatabaseName)
    {
        var builder = new NpgsqlConnectionStringBuilder(new SquidConnectionString(configuration).Value) { Database = TestDatabaseNames.ForProcess(logicalDatabaseName) };

        return builder.ToString();
    }

    internal static void RegisterIsolatedConnectionString(ContainerBuilder builder)
    {
        builder.Register(c => new SquidConnectionString(c.Resolve<IConfiguration>()) { Value = IsolatedConnectionString(c.Resolve<IConfiguration>(), DatabaseName) }).AsSelf().SingleInstance();
    }

    private string ConnectionString => IsolatedConnectionString(CurrentScope.Resolve<IConfiguration>(), DatabaseName);

    private DatabasePackageBlobStore NewStore(string storeNamespace = "") => new(ConnectionString, storeNamespace);

    private static byte[] RandomBytes(long length, int seed)
    {
        var bytes = new byte[length];

        new Random(seed).NextBytes(bytes);

        return bytes;
    }

    private static string Sha(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private static async Task<byte[]> ReadAllAsync(IPackageBlobStore store, string key)
    {
        await using var stream = await store.OpenReadAsync(key, CancellationToken.None);
        using var buffer = new MemoryStream();

        await stream.CopyToAsync(buffer);

        return buffer.ToArray();
    }

    private static Task PutAsync(IPackageBlobStore store, string key, byte[] bytes) => store.PutAsync(key, new MemoryStream(bytes), CancellationToken.None);

    private async Task<long> CountAsync(string table)
    {
        await using var connection = new NpgsqlConnection(ConnectionString);

        await connection.OpenAsync();

        await using var command = new NpgsqlCommand($"SELECT count(*) FROM {table}", connection);

        return (long)(await command.ExecuteScalarAsync())!;
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(1L)]
    [InlineData(Chunk - 1L)]
    [InlineData(Chunk)]
    [InlineData(Chunk + 1L)]
    [InlineData(2L * Chunk)]
    [InlineData(2L * Chunk + 12345)]
    public async Task RoundTrip_IsByteIdentical_AcrossChunkBoundaries(long size)
    {
        var store = NewStore(Guid.NewGuid().ToString("N"));
        var bytes = RandomBytes(size, seed: (int)(size % 9973));

        await PutAsync(store, "acme/web/1.0.0.zip", bytes);

        var read = await ReadAllAsync(store, "acme/web/1.0.0.zip");

        Sha(read).ShouldBe(Sha(bytes));
        read.Length.ShouldBe(bytes.Length);
        (await CountAsync("package_blob_chunk")).ShouldBe(DatabaseBlobChunking.ChunkCount(size));
    }

    [Fact]
    public async Task Put_FromANonSeekableStream_ThatReturnsShortReads_StoresTheWholeContent()
    {
        var store = NewStore();
        var bytes = RandomBytes(Chunk + 777, seed: 5);

        await store.PutAsync("trickle.bin", new TrickleStream(bytes, 100_000), CancellationToken.None);

        Sha(await ReadAllAsync(store, "trickle.bin")).ShouldBe(Sha(bytes));
        (await CountAsync("package_blob_chunk")).ShouldBe(2);
    }

    [Fact]
    public async Task Overwrite_ReplacesTheBlob_AndRemovesTheContentNothingUsesAnyMore()
    {
        var store = NewStore();
        var second = RandomBytes(Chunk + 10, seed: 2);

        await PutAsync(store, "k.zip", RandomBytes(2L * Chunk, seed: 1));
        await PutAsync(store, "k.zip", second);

        Sha(await ReadAllAsync(store, "k.zip")).ShouldBe(Sha(second));
        (await CountAsync("package_blob")).ShouldBe(1);
        (await CountAsync("package_blob_content")).ShouldBe(1);
        (await CountAsync("package_blob_chunk")).ShouldBe(2);
    }

    [Fact]
    public async Task OverwriteWithTheSameContent_ChangesNothing()
    {
        var store = NewStore();
        var bytes = RandomBytes(Chunk + 10, seed: 3);

        await PutAsync(store, "k.zip", bytes);
        await PutAsync(store, "k.zip", bytes);

        Sha(await ReadAllAsync(store, "k.zip")).ShouldBe(Sha(bytes));
        (await CountAsync("package_blob_content")).ShouldBe(1);
        (await CountAsync("package_blob_chunk")).ShouldBe(2);
    }

    [Fact]
    public async Task Delete_RemovesTheBlob_AndItsContent_AndIsQuietForAMissingKey()
    {
        var store = NewStore();

        await PutAsync(store, "k.zip", RandomBytes(Chunk + 1, seed: 4));
        (await store.ExistsAsync("k.zip", CancellationToken.None)).ShouldBeTrue();

        await store.DeleteAsync("k.zip", CancellationToken.None);
        await store.DeleteAsync("k.zip", CancellationToken.None);
        await store.DeleteAsync("never/there.zip", CancellationToken.None);

        (await store.ExistsAsync("k.zip", CancellationToken.None)).ShouldBeFalse();
        (await CountAsync("package_blob_content")).ShouldBe(0);
        (await CountAsync("package_blob_chunk")).ShouldBe(0);
    }

    [Fact]
    public async Task OpenRead_OfAMissingKey_ThrowsTheSameExceptionTheFileSystemStoreDoes()
    {
        var ex = await Should.ThrowAsync<PackageBlobNotFoundException>(() => NewStore().OpenReadAsync("missing/key.zip", CancellationToken.None));

        ex.Key.ShouldBe("missing/key.zip");
    }

    [Fact]
    public async Task InvalidKeys_AreRefused_WithTheSameExceptionTheFileSystemStoreThrows()
    {
        var store = NewStore();

        await Should.ThrowAsync<InvalidPackageBlobKeyException>(() => PutAsync(store, "../escape.zip", [1]));
        await Should.ThrowAsync<InvalidPackageBlobKeyException>(() => store.OpenReadAsync("", CancellationToken.None));
        await Should.ThrowAsync<InvalidPackageBlobKeyException>(() => store.ExistsAsync("a//b", CancellationToken.None));
        await Should.ThrowAsync<InvalidPackageBlobKeyException>(() => store.DeleteAsync("/abs", CancellationToken.None));
    }

    [Fact]
    public async Task TwoKeysWithTheSameContent_ShareOneCopy_AndDeletingOneLeavesTheOtherReadable()
    {
        var store = NewStore();
        var bytes = RandomBytes(2L * Chunk + 5, seed: 6);

        await PutAsync(store, "a/one.zip", bytes);
        await PutAsync(store, "b/two.zip", bytes);

        (await CountAsync("package_blob")).ShouldBe(2);
        (await CountAsync("package_blob_content")).ShouldBe(1, "the same bytes are kept once");
        (await CountAsync("package_blob_chunk")).ShouldBe(3);

        await store.DeleteAsync("a/one.zip", CancellationToken.None);

        Sha(await ReadAllAsync(store, "b/two.zip")).ShouldBe(Sha(bytes));
        (await CountAsync("package_blob_content")).ShouldBe(1);

        await store.DeleteAsync("b/two.zip", CancellationToken.None);

        (await CountAsync("package_blob_content")).ShouldBe(0, "the last key to let go removes the content");
        (await CountAsync("package_blob_chunk")).ShouldBe(0);
    }

    [Fact]
    public async Task OverwritingOneOfTwoSharingKeys_KeepsTheContentTheOtherStillUses()
    {
        var store = NewStore();
        var shared = RandomBytes(Chunk + 1, seed: 7);

        await PutAsync(store, "a.zip", shared);
        await PutAsync(store, "b.zip", shared);
        await PutAsync(store, "a.zip", RandomBytes(10, seed: 8));

        Sha(await ReadAllAsync(store, "b.zip")).ShouldBe(Sha(shared));
        (await CountAsync("package_blob_content")).ShouldBe(2);
    }

    [Fact]
    public async Task AWriteThatFailsMidStream_LeavesNoVisibleBlob_AndNoStagedRows()
    {
        var store = NewStore();

        var ex = await Should.ThrowAsync<IOException>(() => store.PutAsync("half.zip", new FailingStream(RandomBytes(Chunk + Chunk / 2, seed: 9), failAfter: Chunk + 100), CancellationToken.None));

        ex.Message.ShouldContain("source broke");
        (await store.ExistsAsync("half.zip", CancellationToken.None)).ShouldBeFalse();
        (await CountAsync("package_blob")).ShouldBe(0);
        (await CountAsync("package_blob_content")).ShouldBe(0);
        (await CountAsync("package_blob_chunk")).ShouldBe(0);
    }

    [Fact]
    public async Task AWriteThatFailsMidStream_LeavesTheEarlierBlobExactlyAsItWas()
    {
        var store = NewStore();
        var original = RandomBytes(Chunk + 3, seed: 10);

        await PutAsync(store, "k.zip", original);
        await Should.ThrowAsync<IOException>(() => store.PutAsync("k.zip", new FailingStream(RandomBytes(2L * Chunk, seed: 11), failAfter: Chunk + 1), CancellationToken.None));

        Sha(await ReadAllAsync(store, "k.zip")).ShouldBe(Sha(original));
        (await CountAsync("package_blob_content")).ShouldBe(1);
    }

    [Fact]
    public async Task ACancelledWrite_LeavesNothingBehind()
    {
        var store = NewStore();
        using var cts = new CancellationTokenSource();

        await Should.ThrowAsync<OperationCanceledException>(() => store.PutAsync("c.zip", new CancellingStream(RandomBytes(2L * Chunk, seed: 12), cts), cts.Token));

        (await store.ExistsAsync("c.zip", CancellationToken.None)).ShouldBeFalse();
        (await CountAsync("package_blob_chunk")).ShouldBe(0);
    }

    [Fact]
    public async Task TwoPodsWritingTheSameKeyAtOnce_EndWithExactlyOneWholeBlob_AndNoLeftovers()
    {
        var podA = NewStore();
        var podB = NewStore();
        var contents = Enumerable.Range(0, 6).Select(i => RandomBytes(Chunk + 100 + i, seed: 100 + i)).ToList();

        for (var round = 0; round < 4; round++)
        {
            await Task.WhenAll(contents.Select((bytes, i) => PutAsync(i % 2 == 0 ? podA : podB, "race.zip", bytes)));

            var read = await ReadAllAsync(podA, "race.zip");

            contents.Select(Sha).ShouldContain(Sha(read), "the blob is one of the written contents, whole, never a mixture");
            (await CountAsync("package_blob")).ShouldBe(1);
            (await CountAsync("package_blob_content")).ShouldBe(1, "every losing write's content was removed");
            (await CountAsync("package_blob_chunk")).ShouldBe(2);
        }
    }

    [Fact]
    public async Task ManyKeysWritingTheSameContentAtOnce_ShareOneCopy()
    {
        var store = NewStore();
        var bytes = RandomBytes(Chunk + 50, seed: 13);

        await Task.WhenAll(Enumerable.Range(0, 8).Select(i => PutAsync(NewStore(), $"same/{i}.zip", bytes)));

        (await CountAsync("package_blob")).ShouldBe(8);
        (await CountAsync("package_blob_content")).ShouldBe(1);

        await Task.WhenAll(Enumerable.Range(0, 8).Select(i => store.DeleteAsync($"same/{i}.zip", CancellationToken.None)));

        (await CountAsync("package_blob_content")).ShouldBe(0);
    }

    [Fact]
    public async Task DeletingOneKey_WhileAnotherKeyIsBeingWrittenWithTheSameContent_NeverLeavesADanglingKey()
    {
        var bytes = RandomBytes(Chunk + 50, seed: 14);

        for (var round = 0; round < 6; round++)
        {
            var store = NewStore();

            await PutAsync(store, "old.zip", bytes);
            await Task.WhenAll(store.DeleteAsync("old.zip", CancellationToken.None), PutAsync(NewStore(), "new.zip", bytes));

            Sha(await ReadAllAsync(store, "new.zip")).ShouldBe(Sha(bytes));

            await store.DeleteAsync("new.zip", CancellationToken.None);
        }

        (await CountAsync("package_blob_content")).ShouldBe(0);
    }

    [Fact]
    public async Task AReaderKeepsReadingTheBlobItOpened_EvenWhenTheKeyIsOverwrittenMeanwhile()
    {
        var store = NewStore();
        var original = RandomBytes(2L * Chunk + 9, seed: 15);

        await PutAsync(store, "k.zip", original);

        await using var reader = await store.OpenReadAsync("k.zip", CancellationToken.None);

        var firstPart = new byte[Chunk];

        await reader.ReadExactlyAsync(firstPart);
        await PutAsync(NewStore(), "k.zip", RandomBytes(10, seed: 16));

        using var rest = new MemoryStream();

        await reader.CopyToAsync(rest);

        Sha([.. firstPart, .. rest.ToArray()]).ShouldBe(Sha(original));
    }

    [Fact]
    public async Task ListKeys_FiltersByPrefix_HidesProbeKeys_AndKeepsNamespacesApart()
    {
        var space = Guid.NewGuid().ToString("N");
        var store = NewStore(space);
        var other = NewStore(space + "-other");

        await PutAsync(store, "acme/web/1.0.0.zip", [1]);
        await PutAsync(store, "acme/web/2.0.0.zip", [2]);
        await PutAsync(store, "other/x.zip", [3]);
        await PutAsync(store, $"{PackageBlobStoreProbe.KeyPrefix}probe", [4]);
        await PutAsync(other, "acme/web/9.9.9.zip", [5]);

        (await ListAsync(store, "acme/")).ShouldBe(["acme/web/1.0.0.zip", "acme/web/2.0.0.zip"], ignoreOrder: true);
        (await ListAsync(store, string.Empty)).ShouldBe(["acme/web/1.0.0.zip", "acme/web/2.0.0.zip", "other/x.zip"], ignoreOrder: true);
        (await ListAsync(store, "acme/web/1")).ShouldBe(["acme/web/1.0.0.zip"]);
        (await other.ExistsAsync("acme/web/1.0.0.zip", CancellationToken.None)).ShouldBeFalse();
    }

    [Fact]
    public async Task TheSameKey_InTwoNamespaces_HoldsTwoBlobs()
    {
        var a = NewStore("ns-a");
        var b = NewStore("ns-b");

        await PutAsync(a, "k.zip", [1, 1]);
        await PutAsync(b, "k.zip", [2, 2]);

        (await ReadAllAsync(a, "k.zip")).ShouldBe([1, 1]);
        (await ReadAllAsync(b, "k.zip")).ShouldBe([2, 2]);

        await a.DeleteAsync("k.zip", CancellationToken.None);

        (await ReadAllAsync(b, "k.zip")).ShouldBe([2, 2]);
    }

    [Fact]
    public async Task ProviderTest_AgainstTheRealDatabase_WritesReadsBackAndRemovesItsProbe()
    {
        var provider = new DatabasePackageBlobStoreProvider(new SquidConnectionString(CurrentScope.Resolve<IConfiguration>()) { Value = ConnectionString });

        var result = await provider.TestAsync(new PackageBlobStoreConfiguration(), CancellationToken.None);

        result.Success.ShouldBeTrue(result.Message);
        (await CountAsync("package_blob")).ShouldBe(0);
        (await CountAsync("package_blob_content")).ShouldBe(0);
    }

    private static async Task<List<string>> ListAsync(IPackageBlobStore store, string prefix)
    {
        var keys = new List<string>();

        await foreach (var key in store.ListKeysAsync(prefix, CancellationToken.None)) keys.Add(key);

        return keys;
    }

    /// <summary>Hands out at most <paramref name="step"/> bytes per read, like a socket does.</summary>
    private sealed class TrickleStream(byte[] bytes, int step) : Stream
    {
        private int _position;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _position; set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var take = Math.Min(Math.Min(count, step), bytes.Length - _position);

            Array.Copy(bytes, _position, buffer, offset, take);

            _position += take;

            return take;
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class FailingStream(byte[] bytes, int failAfter) : Stream
    {
        private int _position;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _position; set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_position >= failAfter) throw new IOException("source broke");

            var take = Math.Min(Math.Min(count, failAfter - _position), bytes.Length - _position);

            Array.Copy(bytes, _position, buffer, offset, take);

            _position += take;

            return take;
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class CancellingStream(byte[] bytes, CancellationTokenSource cts) : Stream
    {
        private int _position;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => bytes.Length;
        public override long Position { get => _position; set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_position >= Chunk) cts.Cancel();

            var take = Math.Min(Math.Min(count, Chunk - _position % Chunk), bytes.Length - _position);

            Array.Copy(bytes, _position, buffer, offset, take);

            _position += take;

            return take;
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
