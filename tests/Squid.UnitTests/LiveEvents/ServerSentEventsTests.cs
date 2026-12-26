using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Channels;
using Microsoft.AspNetCore.Http;
using Squid.Api.LiveEvents;
using Squid.Core.Services.LiveEvents;

namespace Squid.UnitTests.LiveEvents;

public class ServerSentEventsTests
{
    private static readonly TimeSpan Never = TimeSpan.FromMinutes(5);

    private readonly FakeConnection _connection = new();
    private readonly Channel<LiveEvent> _events = Channel.CreateUnbounded<LiveEvent>();
    private bool _isSourceClosed;

    [Fact]
    public async Task EachEvent_IsSentAtOnce_WithItsNameCursorAndData()
    {
        var writing = WriteAsync(Never);

        await _events.Writer.WriteAsync(Event("snapshot", null, """{"resumed":false}"""));
        (await _connection.NextAsync()).ShouldBe("event: snapshot\ndata: {\"resumed\":false}", "no id: the client has no cursor yet");

        await _events.Writer.WriteAsync(Event("change", 7, """{"lines":[{"messageText":"部署 \n"}]}"""));
        (await _connection.NextAsync()).ShouldBe("id: 7\nevent: change\ndata: {\"lines\":[{\"messageText\":\"部署 \\n\"}]}");

        await _events.Writer.WriteAsync(LiveEvent.Ended("reconnect"));
        (await _connection.NextAsync()).ShouldBe("event: ended\ndata: {\"reason\":\"reconnect\"}", "no id: the client keeps its cursor");

        _events.Writer.Complete();
        await writing;
        (await _connection.RestAsync()).ShouldBeEmpty();
    }

    [Fact]
    public async Task TheStream_IsOpen_BeforeItsFirstEvent()
    {
        var writing = WriteAsync(Never);

        _connection.Http.Response.ContentType.ShouldBe("text/event-stream");
        _connection.Http.Response.Headers.CacheControl.ToString().ShouldBe("no-cache");
        _connection.Http.Response.Headers["X-Accel-Buffering"].ToString().ShouldBe("no", "nginx passes the events on as they come");

        _events.Writer.Complete();
        await writing;
    }

    [Fact]
    public async Task ASilence_IsFilled_AndTheNextEventStillComes()
    {
        var writing = WriteAsync(TimeSpan.FromMilliseconds(20));

        (await _connection.NextAsync()).ShouldBe(": keep-alive");
        (await _connection.NextAsync()).ShouldBe(": keep-alive");

        await _events.Writer.WriteAsync(Event("change", 1, "{}"));
        _events.Writer.Complete();
        await writing;

        (await _connection.RestAsync()).ShouldContain("id: 1\nevent: change\ndata: {}\n\n");
    }

    [Fact]
    public async Task WhenTheClientLeaves_TheSourceIsClosed()
    {
        var writing = WriteAsync(Never);

        _connection.Leave();

        await Should.ThrowAsync<OperationCanceledException>(() => writing.WaitAsync(FakeConnection.Patience));
        _isSourceClosed.ShouldBeTrue();
    }

    // The connection breaks while the next event is awaited: the source must be let go of in order, or its own complaint hides what happened.
    [Fact]
    public async Task WhenTheConnectionBreaks_TheSourceIsClosed_AndTheReasonIsKept()
    {
        _connection.Http.Response.Body = new BrokenStream();

        await Should.ThrowAsync<IOException>(() => WriteAsync(TimeSpan.FromMilliseconds(20)).WaitAsync(FakeConnection.Patience));
        _isSourceClosed.ShouldBeTrue();
    }

    [Fact]
    public async Task WhatTheSourceThrows_IsThrown()
    {
        _events.Writer.Complete(new TimeoutException("the database did not answer"));

        await Should.ThrowAsync<TimeoutException>(() => WriteAsync(Never));
    }

    private Task WriteAsync(TimeSpan keepAlive) => ServerSentEvents.WriteAsync(_connection.Http.Response, SourceAsync(), keepAlive, _connection.Left);

    private async IAsyncEnumerable<LiveEvent> SourceAsync([EnumeratorCancellation] CancellationToken ct = default)
    {
        try
        {
            await foreach (var ev in _events.Reader.ReadAllAsync(ct)) yield return ev;
        }
        finally
        {
            await Task.Delay(20, CancellationToken.None);
            _isSourceClosed = true;
        }
    }

    private static LiveEvent Event(string name, long? cursor, string data) => new(name, cursor, Encoding.UTF8.GetBytes(data));

    // Takes the headers' flush, and nothing after it.
    private sealed class BrokenStream : MemoryStream
    {
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => throw new IOException("the connection broke");

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) => throw new IOException("the connection broke");
    }
}
