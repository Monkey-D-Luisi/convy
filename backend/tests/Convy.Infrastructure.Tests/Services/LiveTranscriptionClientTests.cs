using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Convy.Application.Common.Interfaces;
using Convy.Infrastructure.Services;
using FluentAssertions;
using NSubstitute;

namespace Convy.Infrastructure.Tests.Services;

public class LiveTranscriptionClientTests
{
    private const string Committed = """{"type":"input_audio_buffer.committed","item_id":"turn"}""";
    private const string Completed = """{"type":"conversation.item.input_audio_transcription.completed","item_id":"turn","transcript":"  Two bags. "}""";

    private readonly WebSocket _socket = Substitute.For<WebSocket>();
    private readonly Channel<ReadOnlyMemory<byte>> _audio = Channel.CreateUnbounded<ReadOnlyMemory<byte>>();
    private readonly Channel<(string Json, bool End)> _events = Channel.CreateUnbounded<(string, bool)>();
    private readonly Channel<string> _previews = Channel.CreateUnbounded<string>();
    private readonly List<JsonElement> _requests = [];
    private readonly List<int> _sent = [];
    private int? _failedSend;

    public LiveTranscriptionClientTests()
    {
        _socket.ReceiveAsync(Arg.Any<Memory<byte>>(), Arg.Any<CancellationToken>())
            .Returns(call => ReadEventAsync(call.Arg<Memory<byte>>(), call.Arg<CancellationToken>()));
        _socket.SendAsync(Arg.Any<ReadOnlyMemory<byte>>(), WebSocketMessageType.Text, true, Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                _requests.Add(JsonSerializer.Deserialize<JsonElement>(call.Arg<ReadOnlyMemory<byte>>().Span));
                return _requests.Count == _failedSend
                    ? ValueTask.FromException(new WebSocketException())
                    : ValueTask.CompletedTask;
            });
        QueueEvent("""{"type":"session.created"}""");
    }

    [Fact]
    public async Task TranscribeAsync_DuringSpeech_PublishesCumulativePartialsAndCommitsOnlyOnceOnStop()
    {
        _audio.Writer.TryWrite(new byte[] { 1, 2, 3, 4 });
        var result = TranscribeAsync();
        QueueEvent("""{"type":"conversation.item.input_audio_transcription.delta","item_id":"turn","delta":"Two"}""");
        QueueEvent("""{"type":"conversation.item.input_audio_transcription.delta","item_id":""", false);
        QueueEvent("\"turn\",\"delta\":\" boxes\"}");

        (await _previews.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5))).Should().Be("Two");
        (await _previews.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5))).Should().Be("Two boxes");
        _requests.Should().HaveCount(2);
        _audio.Writer.TryWrite(new byte[] { 5, 6 });
        _audio.Writer.Complete();
        QueueEvent(Committed);
        QueueEvent("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"other","transcript":"Ignore"}""");
        QueueEvent(Completed);

        (await result).Should().Be("Two bags.");
        _sent.Should().Equal(4, 2);
        _requests.Select(x => x.GetProperty("type").GetString()).Should().Equal(
            "session.update", "input_audio_buffer.append", "input_audio_buffer.append", "input_audio_buffer.commit");
        _requests[1].GetProperty("audio").GetBytesFromBase64().Should().Equal(1, 2, 3, 4);
        _requests[2].GetProperty("audio").GetBytesFromBase64().Should().Equal(5, 6);
    }

    [Fact]
    public async Task TranscribeAsync_ConfigurationRejected_NeverUploadsAudioBeforeAcknowledgment()
    {
        _audio.Writer.TryWrite(new byte[4800]);
        var result = TranscribeAsync(acknowledgeSession: false);
        QueueEvent("""{"type":"error","error":{"message":"sensitive"}}""");

        await FluentActions.Awaiting(() => result).Should().ThrowAsync<InvalidOperationException>();

        _sent.Should().BeEmpty();
        _requests.Should().ContainSingle();
        var session = _requests[0].GetProperty("session");
        session.GetProperty("type").GetString().Should().Be("transcription");
        var input = session.GetProperty("audio").GetProperty("input");
        input.GetProperty("format").GetProperty("type").GetString().Should().Be("audio/pcm");
        input.GetProperty("format").GetProperty("rate").GetInt32().Should().Be(24_000);
        input.GetProperty("turn_detection").ValueKind.Should().Be(JsonValueKind.Null);
        var transcription = input.GetProperty("transcription");
        transcription.GetProperty("model").GetString().Should().Be("gpt-live-transcribe");
        transcription.GetProperty("languages").EnumerateArray().Select(x => x.GetString()).Should().Equal("es", "en");
        transcription.GetProperty("delay").GetString().Should().Be("low");
    }

    [Fact]
    public async Task TranscribeAsync_CompletionPrecedesAcknowledgment_MatchesCommittedItem()
    {
        _audio.Writer.TryWrite(new byte[4800]);
        _audio.Writer.Complete();
        var result = TranscribeAsync();
        QueueEvent(Completed);
        QueueEvent(Committed);

        (await result).Should().Be("Two bags.");
    }

    [Fact]
    public async Task TranscribeAsync_EmptyStream_DoesNotCommitOrReportAudio()
    {
        _audio.Writer.Complete();

        (await TranscribeAsync()).Should().BeEmpty();

        _requests.Should().ContainSingle().Which.GetProperty("type").GetString().Should().Be("session.update");
        _sent.Should().BeEmpty();
    }

    [Theory]
    [InlineData("""{"type":"error","error":{"message":"sensitive"}}""")]
    [InlineData("""{"type":"conversation.item.input_audio_transcription.failed","item_id":"turn","error":{"message":"sensitive"}}""")]
    public async Task TranscribeAsync_UpstreamError_StopsRecordingAndHidesProviderDetails(string error)
    {
        _audio.Writer.TryWrite(new byte[4800]);
        var result = TranscribeAsync();
        QueueEvent(error);

        var failure = await FluentActions.Awaiting(() => result).Should().ThrowAsync<InvalidOperationException>();

        failure.Which.Message.Should().NotContain("sensitive");
        _sent.Should().Equal(4800);
        _socket.Received().Dispose();
    }

    [Fact]
    public async Task TranscribeAsync_SecondAppendFails_CountsOnlyFirstAppendAndSkipsCommit()
    {
        _failedSend = 3;
        _audio.Writer.TryWrite(new byte[4800]);
        _audio.Writer.TryWrite(new byte[1600]);
        _audio.Writer.Complete();

        await FluentActions.Awaiting(() => TranscribeAsync()).Should().ThrowAsync<WebSocketException>();

        _sent.Should().Equal(4800);
        _requests.Select(x => x.GetProperty("type").GetString()).Should().Equal(
            "session.update", "input_audio_buffer.append", "input_audio_buffer.append");
        _socket.Received().Dispose();
    }

    [Fact]
    public async Task TranscribeAsync_RecordingCancelled_OnlyReportsSuccessfullySentAudio()
    {
        using var cancellation = new CancellationTokenSource();
        _audio.Writer.TryWrite(new byte[4800]);
        var recording = TranscribeAsync(cancellation.Token);

        cancellation.Cancel();

        await FluentActions.Awaiting(() => recording).Should().ThrowAsync<OperationCanceledException>();
        _sent.Should().Equal(4800);
        _requests.Should().HaveCount(2);
        _socket.Received().Dispose();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    [InlineData(ILiveTranscriptionClient.MaxAudioBytes)]
    public async Task TranscribeAsync_InvalidChunk_StopsBeforeSendingOrChargingIt(int size)
    {
        _audio.Writer.TryWrite(new byte[4800]);
        _audio.Writer.TryWrite(new byte[size]);
        _audio.Writer.Complete();

        await FluentActions.Awaiting(() => TranscribeAsync()).Should().ThrowAsync<InvalidDataException>();

        _sent.Should().Equal(4800);
        _requests.Should().HaveCount(2);
    }

    [Fact]
    public async Task TranscribeAsync_OversizedFragmentedMessage_RejectsItAndStopsUploading()
    {
        _audio.Writer.TryWrite(new byte[4800]);
        var result = TranscribeAsync();
        QueueEvent(new string(' ', 64 * 1024), false);

        await FluentActions.Awaiting(() => result).Should().ThrowAsync<InvalidDataException>();
        _socket.Received().Dispose();
    }

    private Task<string> TranscribeAsync(CancellationToken token = default, bool acknowledgeSession = true)
    {
        if (acknowledgeSession)
            QueueEvent("""{"type":"session.updated"}""");
        return new LiveTranscriptionClient(_ => Task.FromResult(_socket)).TranscribeAsync(
            _audio.Reader.ReadAllAsync(),
            (text, cancellation) => _previews.Writer.WriteAsync(text, cancellation).AsTask(),
            _sent.Add, token);
    }

    private void QueueEvent(string json, bool end = true) => _events.Writer.TryWrite((json, end));

    private async ValueTask<ValueWebSocketReceiveResult> ReadEventAsync(Memory<byte> buffer, CancellationToken token)
    {
        var (json, end) = await _events.Reader.ReadAsync(token);
        var size = Encoding.UTF8.GetBytes(json, buffer.Span);
        return new ValueWebSocketReceiveResult(size, WebSocketMessageType.Text, end);
    }
}
