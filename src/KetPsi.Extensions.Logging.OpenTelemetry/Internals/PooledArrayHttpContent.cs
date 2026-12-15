using System.Net.Http.Headers;

namespace KetPsi.Extensions.Logging.OpenTelemetry.Internals;

internal sealed class PooledArrayHttpContent : HttpContent
{
    private readonly byte[] _buffer;
    private readonly int _length;

    public PooledArrayHttpContent(byte[] buffer, int length)
    {
        _buffer = buffer;
        _length = length;
        Headers.ContentType = new MediaTypeHeaderValue("application/x-protobuf");
    }

    protected override async Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context)
    {
        await stream.WriteAsync(_buffer.AsMemory(0, _length)).ConfigureAwait(false);
    }

    // HttpClient.Send (the export threads' synchronous path) serializes through this; the base class throws.
    protected override void SerializeToStream(Stream stream, System.Net.TransportContext? context, CancellationToken cancellationToken)
    {
        stream.Write(_buffer, 0, _length);
    }

    protected override bool TryComputeLength(out long length)
    {
        length = _length;
        return true;
    }
}