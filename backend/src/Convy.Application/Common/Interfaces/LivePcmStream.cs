using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace Convy.Application.Common.Interfaces;

// Only the authenticated live endpoint can construct this input. File uploads stay on the file API.
public abstract class LivePcmStream : Stream
{
    public const string FileName = "live.pcm";
    public const int FrameLimit = ILiveTranscriptionClient.BytesPerSecond / 2;
    public int SentBytes { get; private set; }
    public TimeSpan SentDuration => TimeSpan.FromSeconds((double)SentBytes / ILiveTranscriptionClient.BytesPerSecond);
    private long? _committedAt;
    public TimeSpan? TimeSinceCommit => _committedAt is long stamp ? Stopwatch.GetElapsedTime(stamp) : null;

    public abstract Task PreviewAsync(string text, CancellationToken cancellationToken);
    public void OnBytesSent(int count) => SentBytes += count;

    public async IAsyncEnumerable<ReadOnlyMemory<byte>> Frames(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var buffer = new byte[FrameLimit];
        int read;
        while ((read = await ReadAsync(buffer.AsMemory(), cancellationToken)) > 0)
            yield return buffer.AsMemory(0, read);
        _committedAt = Stopwatch.GetTimestamp();
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public abstract override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default);
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
