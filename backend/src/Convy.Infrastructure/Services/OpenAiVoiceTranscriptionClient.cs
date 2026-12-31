using Convy.Application.Common.Interfaces;
using OpenAI.Audio;

namespace Convy.Infrastructure.Services;

internal interface IOpenAiVoiceTranscriptionClient
{
    Task<VoiceTranscriptionResult> TranscribeAsync(
        Stream audio,
        string fileName,
        CancellationToken cancellationToken);
}

internal sealed record VoiceTranscriptionResult(
    string Text,
    TimeSpan? Duration,
    string? Language,
    string? Model,
    OpenAiVoiceTokenUsage? Usage);

internal sealed class OpenAiVoiceTranscriptionClient : IOpenAiVoiceTranscriptionClient
{
    private const string TranscriptionPrompt =
        "Shopping list voice note in Spanish or English. Preserve item names, quantities, and units.";

    private readonly AudioClient _audioClient;
    private readonly OpenAiVoiceParsingOptions _options;

    private readonly ILiveTranscriptionClient? _live;

    public OpenAiVoiceTranscriptionClient(
        AudioClient audioClient,
        OpenAiVoiceParsingOptions options,
        ILiveTranscriptionClient? live = null)
    {
        _audioClient = audioClient;
        _options = options;
        _live = live;
    }

    public async Task<VoiceTranscriptionResult> TranscribeAsync(
        Stream audio,
        string fileName,
        CancellationToken cancellationToken)
    {
        if (audio is LivePcmStream stream)
        {
            if (_live is null)
                throw new InvalidOperationException("Live voice is disabled.");
            var text = await _live.TranscribeAsync(stream.Frames(cancellationToken),
                stream.PreviewAsync, stream.OnBytesSent, cancellationToken);
            return new VoiceTranscriptionResult(text, stream.SentDuration, null, ILiveTranscriptionClient.Model, null);
        }

        var options = CreateOptions();

        var result = await _audioClient.TranscribeAudioAsync(audio, fileName, options, cancellationToken);
        var transcription = result.Value;

        return new VoiceTranscriptionResult(
            transcription.Text.Trim(),
            transcription.Duration ?? (transcription.Usage as AudioTranscriptionDurationUsage)?.Duration,
            transcription.Language,
            _options.TranscriptionModel,
            MapUsage(transcription.Usage));
    }

    internal static AudioTranscriptionOptions CreateOptions() =>
        new()
        {
            ResponseFormat = AudioTranscriptionFormat.Simple,
            Prompt = TranscriptionPrompt,
        };

    private static OpenAiVoiceTokenUsage? MapUsage(AudioTranscriptionUsage? usage) =>
        usage switch
        {
            AudioTranscriptionTokenUsage tokenUsage => new OpenAiVoiceTokenUsage(
                tokenUsage.InputTokenCount,
                tokenUsage.OutputTokenCount,
                tokenUsage.TotalTokenCount,
                null,
                null,
                tokenUsage.InputTokenDetails?.AudioTokenCount,
                tokenUsage.InputTokenDetails?.TextTokenCount),
            _ => null,
        };
}
