using Squid.Core.Services.Packages.BuiltIn.Exceptions;

namespace Squid.Core.Services.Packages.Reading;

/// <summary>Passes what is unpacked through, up to a limit, and stops as soon as the caller gives up: a reader of an archive reads past a very large file in one go.</summary>
internal sealed class LimitedReadStream(Stream inner, long maxBytes, CancellationToken ct) : Stream
{
    private long _read;

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => _read; set => throw new NotSupportedException(); }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        ct.ThrowIfCancellationRequested();

        var read = inner.Read(buffer);

        _read += read;

        return _read <= maxBytes ? read : throw new PackageArchiveLimitExceededException($"unpacks to more than {maxBytes} bytes");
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
