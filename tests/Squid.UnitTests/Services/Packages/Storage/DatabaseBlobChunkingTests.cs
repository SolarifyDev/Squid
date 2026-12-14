using System.Linq;
using Squid.Core.Services.Packages.Storage.Providers.Database;

namespace Squid.UnitTests.Services.Packages.Storage;

public sealed class DatabaseBlobChunkingTests
{
    private const int Chunk = DatabaseBlobChunking.ChunkSize;

    [Fact]
    public void ChunkSize_IsPinned_BecauseStoredBlobsAreReadByIt()
    {
        DatabaseBlobChunking.ChunkSize.ShouldBe(2 * 1024 * 1024);
    }

    [Theory]
    [InlineData(0L, 0)]
    [InlineData(1L, 1)]
    [InlineData(Chunk - 1L, 1)]
    [InlineData(Chunk, 1)]
    [InlineData(Chunk + 1L, 2)]
    [InlineData(2L * Chunk, 2)]
    [InlineData(2L * Chunk + 1, 3)]
    [InlineData(300L * 1024 * 1024, 150)]
    [InlineData(5L * 1024 * 1024 * 1024 + 1, 2561)]
    public void ChunkCount_IsTheNumberOfChunksNeeded(long size, int expected)
    {
        DatabaseBlobChunking.ChunkCount(size).ShouldBe(expected);
    }

    [Theory]
    [InlineData(0L, 0, 0)]
    [InlineData(1L, 0, 1)]
    [InlineData(Chunk, 0, Chunk)]
    [InlineData(Chunk, 1, 0)]
    [InlineData(Chunk + 5L, 0, Chunk)]
    [InlineData(Chunk + 5L, 1, 5)]
    [InlineData(Chunk + 5L, 2, 0)]
    [InlineData(2L * Chunk, 1, Chunk)]
    public void ChunkLength_IsFullExceptTheLast_AndZeroBeyondTheEnd(long size, int ordinal, int expected)
    {
        DatabaseBlobChunking.ChunkLength(size, ordinal).ShouldBe(expected);
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(1L)]
    [InlineData(Chunk)]
    [InlineData(Chunk + 1L)]
    [InlineData(3L * Chunk - 1)]
    [InlineData(7L * Chunk)]
    public void ChunkLengths_AddUpToTheSize(long size)
    {
        var total = Enumerable.Range(0, DatabaseBlobChunking.ChunkCount(size)).Sum(i => (long)DatabaseBlobChunking.ChunkLength(size, i));

        total.ShouldBe(size);
    }
}
