using Convy.Application.Common.Interfaces;
using Microsoft.Extensions.Configuration;

namespace Convy.Infrastructure.Services;

internal static class OpenAiTranscriptionCost
{
    internal static decimal? Calculate(IConfiguration configuration, double? seconds, VoiceTranscriptionUsage? usage)
    {
        if (seconds is { } duration && (!double.IsFinite(duration) || duration < 0))
            return null;

        if (usage?.Model == ILiveTranscriptionClient.Model)
            return (decimal?)seconds * OpenAiParsingCost.Price(configuration, "LiveTranscriptionMicrosPerMinute") / 60m;

        if (usage?.Model == "gpt-4o-mini-transcribe" ||
            usage?.Model?.StartsWith("gpt-4o-mini-transcribe-", StringComparison.Ordinal) == true)
        {
            // Simple JSON can omit duration. Input already includes the audio and text subsets.
            if (usage.InputTokens is < 0 || usage.AudioTokens is < 0 || usage.TextTokens is < 0 || usage.OutputTokens is < 0)
                return null;

            var audio = usage.AudioTokens ?? usage.InputTokens - usage.TextTokens;
            var text = usage.TextTokens ?? usage.InputTokens - usage.AudioTokens;
            if (audio is < 0 || text is < 0)
                return null;

            if (audio is { } audioCount && text is { } textCount && usage.OutputTokens is { } output)
            {
                if (usage.InputTokens is { } input && (long)audioCount + textCount != input)
                    return null;

                return TokenCost(audioCount, "TranscriptionAudioInputMicrosPer1KTokens") +
                       TokenCost(textCount, "TranscriptionTextInputMicrosPer1KTokens") +
                       TokenCost(output, "TranscriptionTextOutputMicrosPer1KTokens");
            }
        }

        return (decimal?)seconds * OpenAiParsingCost.Price(configuration, "TranscriptionAudioInputMicrosPerSecond");

        decimal? TokenCost(int tokens, string key) =>
            tokens == 0 ? 0m : tokens / 1000m * OpenAiParsingCost.Price(configuration, key);
    }
}
