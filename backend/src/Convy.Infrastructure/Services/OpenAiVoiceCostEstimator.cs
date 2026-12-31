using Convy.Application.Common.Interfaces;
using Microsoft.Extensions.Configuration;

namespace Convy.Infrastructure.Services;

public class OpenAiVoiceCostEstimator(IConfiguration configuration) : IOpenAiVoiceCostEstimator
{
    public long? EstimateMicros(VoiceParsingTelemetry telemetry)
    {
        var parsing = OpenAiParsingCost.Calculate(configuration, telemetry.InputTokens,
            telemetry.OutputTokens, telemetry.CachedTokens, telemetry.CacheWriteTokens, telemetry.ServiceTier);
        decimal total = parsing ?? 0;
        if (parsing is null && (telemetry.InputTokens is not null || telemetry.OutputTokens is not null ||
            telemetry.CachedTokens is not null || telemetry.CacheWriteTokens is not null)) return null;
        if (telemetry.Transcription is not null || telemetry.AudioDurationSeconds is not null)
        {
            var transcription = OpenAiTranscriptionCost.Calculate(configuration, telemetry.AudioDurationSeconds,
                telemetry.Transcription);
            if (transcription is null) return null;
            total += transcription.Value;
        }
        else if (parsing is null) return null;
        return (long)Math.Round(total, MidpointRounding.AwayFromZero);
    }
}
