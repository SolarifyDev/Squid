using System.IO;
using System.IO.Pipelines;
using System.Text;
using Microsoft.AspNetCore.Http;

namespace Squid.UnitTests.LiveEvents;

/// <summary>A request whose answer is read while it is still being written, as its client would.</summary>
public sealed class FakeConnection : IDisposable
{
    /// <summary>What a test waits at most for something that should come at once: plenty for a busy machine, and only a failure ever waits that long.</summary>
    public static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    private readonly Pipe _body = new();
    private readonly StreamReader _client;
    private readonly CancellationTokenSource _left = new();

    public FakeConnection()
    {
        _client = new StreamReader(_body.Reader.AsStream(), Encoding.UTF8);

        Http = new DefaultHttpContext { RequestAborted = _left.Token };
        Http.Response.Body = _body.Writer.AsStream();
    }

    public HttpContext Http { get; }

    public CancellationToken Left => _left.Token;

    public void Leave() => _left.Cancel();

    /// <summary>The next event or comment, without its closing blank line.</summary>
    public async Task<string> NextAsync()
    {
        var text = new StringBuilder();

        while (await _client.ReadLineAsync(new CancellationTokenSource(Patience).Token) is { Length: > 0 } line) text.Append(text.Length == 0 ? "" : "\n").Append(line);

        return text.ToString();
    }

    /// <summary>What is left once nobody writes any more.</summary>
    public async Task<string> RestAsync()
    {
        await _body.Writer.CompleteAsync();

        return await _client.ReadToEndAsync();
    }

    public void Dispose() => _left.Dispose();
}
