using System.Diagnostics;
using Convy.Application.Common.Interfaces;
using Convy.Application.Features.Tasks.Commands;
using Microsoft.Extensions.Logging;

namespace Convy.Infrastructure.Services;

internal sealed class OpenAiTaskVoiceParsingService : ITaskVoiceParsingService
{
    private readonly IOpenAiVoiceTranscriptionClient _transcriptionClient;
    private readonly IOpenAiVoiceTaskParser _taskParser;
    private readonly IAiUsageRecorder _usageRecorder;
    private readonly OpenAiVoiceParsingOptions _options;
    private readonly ILogger<OpenAiTaskVoiceParsingService> _logger;

    public OpenAiTaskVoiceParsingService(
        IOpenAiVoiceTranscriptionClient transcriptionClient,
        IOpenAiVoiceTaskParser taskParser,
        IAiUsageRecorder usageRecorder,
        OpenAiVoiceParsingOptions options,
        ILogger<OpenAiTaskVoiceParsingService> logger)
    {
        _transcriptionClient = transcriptionClient;
        _taskParser = taskParser;
        _usageRecorder = usageRecorder;
        _options = options;
        _logger = logger;
    }

    public async Task<TaskVoiceParsingResult> ParseAudioAsync(
        Stream audio,
        string fileName,
        Guid householdId,
        IReadOnlyList<TaskVoiceHouseholdMember> householdMembers,
        string timeZoneId,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        var session = new OpenAiVoiceSession(audio, householdId, _usageRecorder, _logger, cancellationToken);
        var (transcription, _) = await session.TranscribeAsync(
            _transcriptionClient, fileName, "task_transcription", _options.TranscriptionModel);

        if (string.IsNullOrWhiteSpace(transcription.Text))
            return new TaskVoiceParsingResult(string.Empty, []);

        var parsingStopwatch = Stopwatch.StartNew();
        VoiceTaskParsingResult parsed;
        try
        {
            parsed = await _taskParser.ParseAsync(transcription.Text, householdMembers, timeZoneId, now, cancellationToken);
        }
        catch (Exception ex)
        {
            await session.RecordAsync("task_parsing", _options.ParsingModel, parsingStopwatch.Elapsed,
                null, errorType: ex.GetType().Name);
            throw;
        }
        parsingStopwatch.Stop();
        var parseFailed = parsed.Status == "parse_error";

        await session.RecordAsync("task_parsing", parsed.Model ?? _options.ParsingModel, parsingStopwatch.Elapsed,
            parsed.Usage, errorType: parseFailed ? "invalid_json" : null);

        _logger.LogInformation(
            "OpenAI voice task parsing completed result={Result} taskCount={TaskCount} model={Model} serviceTier={ServiceTier}",
            parseFailed ? "parse_error" : parsed.Tasks.Count == 0 ? "parse_empty" : "success",
            parsed.Tasks.Count,
            parsed.Model,
            parsed.Usage?.ServiceTier);

        return new TaskVoiceParsingResult(transcription.Text, parsed.Tasks);
    }
}
