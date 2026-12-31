using System.Diagnostics;
using Convy.Application.Common.Interfaces;
using Microsoft.Extensions.Logging;

namespace Convy.Infrastructure.Services;

internal sealed class OpenAiVoiceSession(
    Stream audio,
    Guid householdId,
    IAiUsageRecorder recorder,
    ILogger logger,
    CancellationToken cancellationToken)
{
    private readonly LivePcmStream? _live = audio as LivePcmStream;

    // A disconnected stream may never commit. No post-commit latency elapsed in that case.
    public TimeSpan Elapsed(Stopwatch stopwatch) =>
        _live is null ? stopwatch.Elapsed : _live.TimeSinceCommit ?? TimeSpan.Zero;

    public async Task<(VoiceTranscriptionResult Result, TimeSpan Elapsed)> TranscribeAsync(
        IOpenAiVoiceTranscriptionClient client, string fileName, string operation, string fileModel)
    {
        var stopwatch = Stopwatch.StartNew();
        VoiceTranscriptionResult transcription;
        try
        {
            transcription = await client.TranscribeAsync(audio, fileName, cancellationToken);
        }
        catch (Exception ex)
        {
            await RecordAsync(operation, _live is null ? fileModel : ILiveTranscriptionClient.Model,
                Elapsed(stopwatch), null, _live?.SentDuration.TotalSeconds, ex.GetType().Name);
            throw;
        }

        var elapsed = Elapsed(stopwatch);
        await RecordAsync(operation, transcription.Model ?? fileModel, elapsed,
            transcription.Usage, transcription.Duration?.TotalSeconds);
        return (transcription, elapsed);
    }

    public async Task RecordAsync(string operation, string? model, TimeSpan elapsed, OpenAiVoiceTokenUsage? usage,
        double? audioDurationSeconds = null, string? errorType = null)
    {
        var request = new AiUsageRecordRequest(
            householdId, "voice", operation, model, errorType is null ? "success" : "failure",
            (long)elapsed.TotalMilliseconds, usage?.InputTokenCount, usage?.OutputTokenCount,
            usage?.CachedTokenCount, usage?.ReasoningTokenCount, usage?.AudioTokenCount,
            usage?.TextTokenCount, audioDurationSeconds, errorType, usage?.CacheWriteTokenCount, usage?.ServiceTier);

        // A provider charge can outlive the client socket. Bound the independent write.
        using var timeout = _live is null ? null : new CancellationTokenSource(TimeSpan.FromSeconds(3));
        try
        {
            await recorder.RecordAsync(request, timeout?.Token ?? cancellationToken);
        }
        catch (Exception ex) when (errorType is not null)
        {
            logger.LogWarning("Voice failure telemetry unavailable operation={Operation} exceptionType={ExceptionType}",
                operation, ex.GetType().Name);
        }
    }
}
