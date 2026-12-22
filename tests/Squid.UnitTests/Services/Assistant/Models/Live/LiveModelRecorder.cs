using System.IO;
using System.Net.Http;
using Squid.Core.Services.Http;

namespace Squid.UnitTests.Services.Assistant.Models.Live;

/// <summary>
/// An HTTP handler that tees the raw response bytes (and the request body) of each call so they can be saved as regression fixtures.
/// It calls through the handler the product uses, so what is checked is the real connection. Headers are never recorded, and the key is scrubbed from everything written, so Authorization / x-api-key cannot reach the disk.
/// </summary>
internal sealed class LiveModelRecorder(string apiKey) : DelegatingHandler(ModelHttpClient.CreateHandler())
{
    private readonly List<(string Request, MemoryStream Response)> _calls = [];

    public IReadOnlyList<(string Request, MemoryStream Response)> Calls => _calls;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var body = request.Content == null ? string.Empty : await request.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        var response = await base.SendAsync(request, ct).ConfigureAwait(false);
        var copy = new MemoryStream();

        _calls.Add((body, copy));

        var original = response.Content;
        var tee = new TeeStream(await original.ReadAsStreamAsync(ct).ConfigureAwait(false), copy);

        response.Content = new StreamContent(tee);

        foreach (var header in original.Headers) response.Content.Headers.TryAddWithoutValidation(header.Key, header.Value);

        return response;
    }

    public void Save(string dir, string format, string scenario)
    {
        Directory.CreateDirectory(dir);

        for (var i = 0; i < _calls.Count; i++)
        {
            var name = i == 0 ? $"{format}-{scenario}" : $"{format}-{scenario}-turn{i + 1}";

            File.WriteAllText(Path.Combine(dir, $"{name}.request.json"), Scrub(_calls[i].Request));
            File.WriteAllText(Path.Combine(dir, $"{name}.sse"), Scrub(System.Text.Encoding.UTF8.GetString(_calls[i].Response.ToArray())));
        }
    }

    private string Scrub(string text) => text.Replace(apiKey, "REDACTED", StringComparison.Ordinal);

    private sealed class TeeStream(Stream inner, Stream copy) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var n = inner.Read(buffer, offset, count);

            copy.Write(buffer, offset, n);

            return n;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            var n = await inner.ReadAsync(buffer, ct).ConfigureAwait(false);

            copy.Write(buffer.Span[..n]);

            return n;
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing) inner.Dispose();

            base.Dispose(disposing);
        }
    }
}
