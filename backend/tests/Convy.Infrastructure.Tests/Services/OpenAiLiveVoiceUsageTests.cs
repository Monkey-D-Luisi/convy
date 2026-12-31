using Convy.Application.Common.Interfaces;
using Convy.Domain.Repositories;
using Convy.Domain.ValueObjects;
using Convy.Infrastructure.Services;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using OpenAI.Audio;
using OpenAI.Responses;

namespace Convy.Infrastructure.Tests.Services;

public class OpenAiLiveVoiceUsageTests
{
    private readonly OpenAiVoiceParsingOptions _options = new("gpt-4o-mini-transcribe", "gpt-6-luna");
    private readonly IAiUsageRecorder _recorder = Substitute.For<IAiUsageRecorder>();
    private readonly Guid _householdId = Guid.NewGuid();

    [Theory]
    [InlineData("transcription")]
    [InlineData("task_transcription")]
    public async Task ParseAudioAsync_WhenDisconnected_RecordsOnlySentAudioWithIndependentToken(string operation)
    {
        using var request = new CancellationTokenSource();
        await using var stream = new LiveAudio();
        var client = Client(new LiveProvider(request));
        var tasks = new OpenAiTaskVoiceParsingService(client, new OpenAiVoiceTaskParser(new Responses(), _options),
            _recorder, _options, NullLogger<OpenAiTaskVoiceParsingService>.Instance);

        Func<Task> parse = operation == "transcription"
            ? () => Shopping(client).ParseAudioAsync(stream, LivePcmStream.FileName, _householdId, request.Token)
            : () => tasks.ParseAudioAsync(stream, LivePcmStream.FileName, _householdId, [], "UTC",
                DateTimeOffset.UtcNow, request.Token);

        await parse.Should().ThrowAsync<OperationCanceledException>();
        await _recorder.Received(1).RecordAsync(Arg.Any<AiUsageRecordRequest>(), Arg.Any<CancellationToken>());
        await _recorder.Received().RecordAsync(Arg.Is<AiUsageRecordRequest>(r =>
            r.HouseholdId == _householdId && r.Operation == operation && r.Status == "failure" &&
            r.Model == "gpt-live-transcribe" && r.AudioDurationSeconds == 0.5 && r.LatencyMs == 0),
            Arg.Is<CancellationToken>(t => t.CanBeCanceled && !t.IsCancellationRequested && t != request.Token));
    }

    [Fact]
    public async Task ParseAudioAsync_WithLiveCommit_UsesPostCommitLatencyForTranscriptionAndTotal()
    {
        await using var stream = new LiveAudio();
        var service = Shopping(Client(new LiveProvider()));

        var result = await service.ParseAudioAsync(stream, LivePcmStream.FileName, _householdId);

        var telemetry = result.Telemetry!;
        telemetry.LatencyMs.Should().BeInRange(0, (long)stream.TimeSinceCommit!.Value.TotalMilliseconds);
        telemetry.AudioDurationSeconds.Should().Be(0.5);
        telemetry.Transcription!.Model.Should().Be("gpt-live-transcribe");
        await _recorder.Received().RecordAsync(Arg.Is<AiUsageRecordRequest>(r =>
            r.Operation == "transcription" && r.Status == "success" && r.LatencyMs <= telemetry.LatencyMs &&
            r.Model == "gpt-live-transcribe" && r.AudioDurationSeconds == 0.5), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ParseAudioAsync_WhenShoppingJsonFails_PreservesUsageAndRethrows()
    {
        await using var stream = new LiveAudio();
        var service = Shopping(Client(new LiveProvider()), "invalid");
        var parse = () => service.ParseAudioAsync(stream, LivePcmStream.FileName, _householdId);

        var failure = (await parse.Should().ThrowAsync<InvalidVoiceItemsException>()).Which;

        failure.Telemetry!.Status.Should().Be(VoiceParseStatus.ProviderError);
        failure.Telemetry.ServiceTier.Should().Be("fast");
        failure.Telemetry.InputTokens.Should().Be(100);
        failure.Telemetry.AudioDurationSeconds.Should().Be(0.5);
        await _recorder.Received(2).RecordAsync(Arg.Any<AiUsageRecordRequest>(), Arg.Any<CancellationToken>());
        await _recorder.Received().RecordAsync(Arg.Is<AiUsageRecordRequest>(r =>
            r.Operation == "parsing" && r.Status == "failure" && r.ErrorType == "invalid_json" &&
            r.ServiceTier == "fast" && r.InputTokens == 100 && r.OutputTokens == 20 && r.CacheWriteTokens == 30),
            Arg.Any<CancellationToken>());
    }

    private OpenAiVoiceTranscriptionClient Client(ILiveTranscriptionClient live) =>
        new(Substitute.For<AudioClient>(), _options, live);

    private OpenAiVoiceParsingService Shopping(IOpenAiVoiceTranscriptionClient client, string output = """{"items":[]}""") =>
        new(client, new OpenAiVoiceItemParser(new Responses(output), _options), Substitute.For<IListItemRepository>(),
            _recorder, _options, NullLogger<OpenAiVoiceParsingService>.Instance);

    private sealed class Responses(string output = """{"tasks":[]}""") : IOpenAiResponsesClient
    {
        public Task<OpenAiResponsesResult> CreateResponseAsync(CreateResponseOptions options, CancellationToken token) =>
            Task.FromResult(new OpenAiResponsesResult(output, new(100, 20, 120, 50, 4, null, null, 30, "fast"),
                "gpt-6-luna", "completed"));
    }

    private sealed class LiveProvider(CancellationTokenSource? disconnect = null) : ILiveTranscriptionClient
    {
        public async Task<string> TranscribeAsync(IAsyncEnumerable<ReadOnlyMemory<byte>> audio,
            Func<string, CancellationToken, Task> onPartial, Action<int> onBytesSent, CancellationToken cancellationToken)
        {
            await foreach (var chunk in audio.WithCancellation(cancellationToken))
            {
                onBytesSent(chunk.Length);
                disconnect?.Cancel();
                cancellationToken.ThrowIfCancellationRequested();
            }
            return "milk";
        }
    }

    private sealed class LiveAudio : LivePcmStream
    {
        private bool _sent;
        public override Task PreviewAsync(string text, CancellationToken cancellationToken) => Task.CompletedTask;
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_sent) return ValueTask.FromResult(0);
            _sent = true;
            return ValueTask.FromResult(ILiveTranscriptionClient.BytesPerSecond / 2);
        }
    }
}
