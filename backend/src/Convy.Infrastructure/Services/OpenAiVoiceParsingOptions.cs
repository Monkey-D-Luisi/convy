using OpenAI.Responses;

namespace Convy.Infrastructure.Services;

internal sealed record OpenAiVoiceParsingOptions(
    string TranscriptionModel,
    string ParsingModel,
    int MaxParsedItems = 20,
    int MaxOutputTokenCount = 1200,
    string ParsingServiceTier = "fast")
{
    internal static ResponseServiceTier? ResolveServiceTier(string model, string tier)
    {
        if (model != "gpt-6-luna")
            return null;

        return tier.Equals("fast", StringComparison.OrdinalIgnoreCase)
            ? new ResponseServiceTier("fast")
            : ResponseServiceTier.Default;
    }
}
