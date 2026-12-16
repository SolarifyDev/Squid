using System.IO;
using System.Linq;
using System.Text;
using Squid.Core.Services.Assistant.Models;
using Squid.Core.Services.Assistant.Models.Exceptions;
using Squid.Core.Services.Assistant.Models.Formats.Anthropic;
using Squid.Core.Services.Assistant.Models.Formats.OpenAiChat;
using Squid.Message.Models.Assistant;

namespace Squid.UnitTests.Services.Assistant.Models;

/// <summary>A run has no time limit, so a hostile or broken endpoint is bounded by size: one line, one event, one answer's text, one tool call's arguments and the number of calls, in every format, as the invalid-response error.</summary>
public class ModelStreamLimitsTests
{
    private static string Chunk(string content) => $"data: {{\"choices\":[{{\"index\":0,\"delta\":{{\"content\":\"{content}\"}},\"finish_reason\":null}}]}}\n\n";

    private static string ArgumentsChunk(int index, string fragment, string idAndName = null) => $"data: {{\"choices\":[{{\"index\":0,\"delta\":{{\"tool_calls\":[{{\"index\":{index}{idAndName},\"function\":{{\"arguments\":\"{fragment}\"}}}}]}},\"finish_reason\":null}}]}}\n\n";

    private static string StartCall(int index) => $"data: {{\"choices\":[{{\"index\":0,\"delta\":{{\"tool_calls\":[{{\"index\":{index},\"id\":\"c{index}\",\"type\":\"function\",\"function\":{{\"name\":\"echo\",\"arguments\":\"\"}}}}]}},\"finish_reason\":null}}]}}\n\n";

    private static async Task<List<ModelStreamEvent>> ParseOpenAiAsync(string transcript)
    {
        var parser = new OpenAiChatStreamParser();
        var events = new List<ModelStreamEvent>();

        foreach (var sse in await ModelStreamTestSupport.ReadSseAsync(transcript))
        {
            events.AddRange(parser.Feed(sse));

            if (parser.IsDone) break;
        }

        return events;
    }

    // ── The event stream ────────────────────────────────────────────────────

    [Fact]
    public async Task ALineAtTheLimit_IsRead_AndOneCharacterMore_IsRefused()
    {
        var atLimit = new string('a', ModelStreamLimits.MaxSseLineChars - "data: ".Length);

        (await ModelStreamTestSupport.ReadSseAsync($"data: {atLimit}\n\n")).Single().Data.Length.ShouldBe(atLimit.Length);

        var ex = await Should.ThrowAsync<ModelResponseInvalidException>(() => ModelStreamTestSupport.ReadSseAsync($"data: {atLimit}a\n\n"));

        ex.Message.ShouldContain("4 MB");
    }

    [Fact]
    public async Task ALineWithoutAnEnd_IsRefused_AfterAboutTheLimit_NotAfterTheWholeStream()
    {
        using var endless = new EndlessStream((byte)'a');

        await Should.ThrowAsync<ModelResponseInvalidException>(async () =>
        {
            await foreach (var _ in SseReader.ReadAsync(endless, CancellationToken.None)) { }
        });

        endless.BytesRead.ShouldBeLessThan(ModelStreamLimits.MaxSseLineChars + 256 * 1024, "the reader stops as soon as the line is too long: it does not read on and check afterwards");
    }

    [Fact]
    public async Task ManyLinesOfOneEvent_AreBoundedToo()
    {
        var line = "data: " + new string('a', 1024 * 1024 - 6) + "\n";
        var transcript = string.Concat(Enumerable.Repeat(line, 5));

        await Should.ThrowAsync<ModelResponseInvalidException>(() => ModelStreamTestSupport.ReadSseAsync(transcript + "\n"));
    }

    [Theory]
    [InlineData("data: a\r\ndata: b\r\n\r\n")]
    [InlineData("data: a\rdata: b\r\r")]
    [InlineData("data: a\ndata: b\n\n")]
    [InlineData("data: a\n\rdata: b\n\r")]
    public async Task LineEndings_AreAnyOfLfCrAndCrLf(string transcript)
    {
        var events = await ModelStreamTestSupport.ReadSseAsync(transcript);

        events.Count.ShouldBeGreaterThanOrEqualTo(1);
        string.Join("|", events.Select(e => e.Data)).ShouldContain("a");
    }

    [Fact]
    public async Task ACrLfSplitAcrossTwoReads_IsOneLineEnd()
    {
        using var split = new ChunkedStream("data: one\r", "\ndata: two\r\n", "\r\n");

        var events = new List<SseEvent>();

        await foreach (var sse in SseReader.ReadAsync(split, CancellationToken.None)) events.Add(sse);

        events.Select(e => e.Data).ShouldBe(["one\ntwo"]);
    }

    // ── One answer ──────────────────────────────────────────────────────────

    [Fact]
    public async Task AnAnswersText_IsAtMostTwoMegabytes_InEveryFormat()
    {
        var piece = new string('a', 100_000);
        var fits = string.Concat(Enumerable.Repeat(Chunk(piece), 20)) + Chunk(new string('a', ModelStreamLimits.MaxAnswerTextChars - 20 * piece.Length));
        var tooMuch = fits + Chunk("a");

        (await ParseOpenAiAsync(fits)).OfType<ModelTextDelta>().Sum(e => e.Text.Length).ShouldBe(ModelStreamLimits.MaxAnswerTextChars);
        await Should.ThrowAsync<ModelResponseInvalidException>(() => ParseOpenAiAsync(tooMuch));

        var anthropic = new AnthropicStreamParser();
        var delta = $"{{\"type\":\"content_block_delta\",\"index\":0,\"delta\":{{\"type\":\"text_delta\",\"text\":\"{piece}\"}}}}";
        var sent = 0;

        Should.Throw<ModelResponseInvalidException>(() =>
        {
            for (; sent < 30; sent++) anthropic.Feed(new SseEvent("content_block_delta", delta)).ToList();
        });
        sent.ShouldBe(20, "the 21st piece goes over two megabytes (100,000 characters each)");
    }

    [Fact]
    public async Task AToolCallsArguments_AreAtMostOneMegabyte_InEveryFormat()
    {
        var piece = new string('a', 100_000);
        var lead = StartCall(0) + ArgumentsChunk(0, "{\\\"k\\\":\\\"");
        var tenPieces = string.Concat(Enumerable.Repeat(ArgumentsChunk(0, piece), 10));

        await Should.ThrowAsync<ModelResponseInvalidException>(() => ParseOpenAiAsync(lead + tenPieces + ArgumentsChunk(0, new string('a', ModelStreamLimits.MaxToolArgumentsChars - 10 * piece.Length)) + ArgumentsChunk(0, "b")));

        var anthropic = new AnthropicStreamParser();

        anthropic.Feed(new SseEvent("content_block_start", "{\"type\":\"content_block_start\",\"index\":0,\"content_block\":{\"type\":\"tool_use\",\"id\":\"t\",\"name\":\"echo\"}}")).ToList();

        var delta = $"{{\"type\":\"content_block_delta\",\"index\":0,\"delta\":{{\"type\":\"input_json_delta\",\"partial_json\":\"{piece}\"}}}}";
        var sent = 0;

        Should.Throw<ModelResponseInvalidException>(() =>
        {
            for (; sent < 20; sent++) anthropic.Feed(new SseEvent("content_block_delta", delta)).ToList();
        });
        sent.ShouldBe(10);
    }

    [Fact]
    public async Task ATurn_HoldsAtMostSixtyFourToolCalls_InEveryFormat()
    {
        var sixtyFour = string.Concat(Enumerable.Range(0, 64).Select(StartCall));

        (await ParseOpenAiAsync(sixtyFour + "data: {\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"tool_calls\"}]}\n\n")).OfType<ModelToolCallCompleted>().Count().ShouldBe(64);
        await Should.ThrowAsync<ModelResponseInvalidException>(() => ParseOpenAiAsync(sixtyFour + StartCall(64)));

        var anthropic = new AnthropicStreamParser();

        for (var i = 0; i < 64; i++) anthropic.Feed(new SseEvent("content_block_start", $"{{\"type\":\"content_block_start\",\"index\":{i},\"content_block\":{{\"type\":\"tool_use\",\"id\":\"t{i}\",\"name\":\"echo\"}}}}")).ToList();

        Should.Throw<ModelResponseInvalidException>(() => anthropic.Feed(new SseEvent("content_block_start", "{\"type\":\"content_block_start\",\"index\":64,\"content_block\":{\"type\":\"tool_use\",\"id\":\"t64\",\"name\":\"echo\"}}")).ToList());
    }

    [Fact]
    public async Task CompletedCalls_CountTowardsTheSixtyFour_InTheSameTurn()
    {
        var first = string.Concat(Enumerable.Range(0, 40).Select(StartCall)) + "data: {\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"tool_calls\"}]}\n\n";
        var more = string.Concat(Enumerable.Range(0, 25).Select(StartCall));

        await Should.ThrowAsync<ModelResponseInvalidException>(() => ParseOpenAiAsync(first + more));
    }

    private sealed class EndlessStream(byte fill) : Stream
    {
        public long BytesRead { get; private set; }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => Fill(buffer.AsSpan(offset, count));
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => ValueTask.FromResult(Fill(buffer.Span));
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        private int Fill(Span<byte> span)
        {
            var count = Math.Min(span.Length, 16 * 1024);

            span[..count].Fill(fill);
            BytesRead += count;

            return count;
        }
    }

    private sealed class ChunkedStream(params string[] chunks) : Stream
    {
        private int _next;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_next >= chunks.Length) return ValueTask.FromResult(0);

            var bytes = Encoding.UTF8.GetBytes(chunks[_next++]);

            bytes.CopyTo(buffer);

            return ValueTask.FromResult(bytes.Length);
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
