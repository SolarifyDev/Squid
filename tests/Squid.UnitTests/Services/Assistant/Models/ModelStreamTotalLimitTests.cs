using System.IO;
using System.Text;
using Squid.Core.Services.Assistant.Models;
using Squid.Core.Services.Assistant.Models.Exceptions;

namespace Squid.UnitTests.Services.Assistant.Models;

/// <summary>A run has no clock, so one response is bounded in total bytes: an endpoint streaming endless tiny events (each far under every per-event limit) ends as an invalid response.</summary>
public class ModelStreamTotalLimitTests
{
    [Fact]
    public void TheTotalLimit_IsSixtyFourMegabytes() => ModelStreamLimits.MaxResponseBytes.ShouldBe(64L * 1024 * 1024);

    [Fact]
    public async Task AnEndpointThatStreamsEndlessTinyEvents_IsStoppedAtTheLimit_AfterReadingNoMoreThanItAllows()
    {
        var endless = new EndlessEvents();
        var events = 0;

        var ex = await Should.ThrowAsync<ModelResponseInvalidException>(async () =>
        {
            await foreach (var _ in SseReader.ReadAsync(endless, CancellationToken.None).WithCancellation(new CancellationTokenSource(TimeSpan.FromSeconds(60)).Token)) events++;
        });

        ex.Message.ShouldContain("longer than 64 MB");
        events.ShouldBeGreaterThan(1_000_000, "every event was tiny: no per-event limit was near");
        endless.BytesGiven.ShouldBeLessThan(ModelStreamLimits.MaxResponseBytes + 64 * 1024, "reading stopped within one read of the limit");
    }

    [Fact]
    public async Task AResponseExactlyAtTheLimit_Passes_AndOneByteMoreFails()
    {
        var at = Encoding.UTF8.GetBytes("data: abcd\n\ndata: abcd\n\n");

        (await ReadAllAsync(at, at.Length)).Count.ShouldBe(2);

        await Should.ThrowAsync<ModelResponseInvalidException>(() => ReadAllAsync(at, at.Length - 1));
    }

    private static async Task<List<SseEvent>> ReadAllAsync(byte[] bytes, long limit)
    {
        var events = new List<SseEvent>();
        await using var stream = new TotalLimitedStream(new MemoryStream(bytes), limit);

        await foreach (var sse in SseReader.ReadAsync(stream, CancellationToken.None)) events.Add(sse);

        return events;
    }

    /// <summary>Gives "data: x" events for ever, and counts the bytes it gave.</summary>
    private sealed class EndlessEvents : Stream
    {
        private static readonly byte[] Event = Encoding.UTF8.GetBytes("data: x\n\n");

        public long BytesGiven { get; private set; }

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => ValueTask.FromResult(Fill(buffer.Span));

        public override int Read(byte[] buffer, int offset, int count) => Fill(buffer.AsSpan(offset, count));

        private int Fill(Span<byte> buffer)
        {
            for (var i = 0; i < buffer.Length; i++) buffer[i] = Event[(BytesGiven + i) % Event.Length];

            BytesGiven += buffer.Length;

            return buffer.Length;
        }

        public override void Flush() { }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
