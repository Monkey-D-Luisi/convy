namespace Convy.Application.Common.Interfaces;

public interface ILiveTranscriptionClient
{
    const string Model = "gpt-live-transcribe";
    const int SampleRate = 24_000;
    const int BytesPerSecond = SampleRate * sizeof(short);
    const int MaxAudioBytes = 30 * BytesPerSecond;

    // One PCM16 mono turn. Partials replace the preview. Report bytes after each successful append.
    Task<string> TranscribeAsync(
        IAsyncEnumerable<ReadOnlyMemory<byte>> audio,
        Func<string, CancellationToken, Task> onPartial,
        Action<int> onBytesSent,
        CancellationToken cancellationToken = default);
}
