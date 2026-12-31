using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Convy.Application.Common.Interfaces;

namespace Convy.Infrastructure.Services;

internal sealed class LiveTranscriptionClient(Func<CancellationToken, Task<WebSocket>> connect)
    : ILiveTranscriptionClient
{
    private static readonly Uri Endpoint = new("wss://api.openai.com/v1/realtime?intent=transcription");
    private const string Delta = "conversation.item.input_audio_transcription.delta";
    private const string Completed = "conversation.item.input_audio_transcription.completed";
    private const string Failed = "conversation.item.input_audio_transcription.failed";
    private const int MaxTranscriptLength = 4096;

    private static readonly ReadOnlyMemory<byte> Commit = """{"type":"input_audio_buffer.commit"}"""u8.ToArray();
    private static readonly byte[] SessionUpdate = JsonSerializer.SerializeToUtf8Bytes(new
    {
        type = "session.update",
        session = new
        {
            type = "transcription",
            audio = new
            {
                input = new
                {
                    format = new { type = "audio/pcm", rate = ILiveTranscriptionClient.SampleRate },
                    transcription = new
                    {
                        model = ILiveTranscriptionClient.Model,
                        languages = new[] { "es", "en" },
                        delay = "low"
                    },
                    turn_detection = (object?)null
                }
            }
        }
    });

    public LiveTranscriptionClient(string apiKey) : this(token => ConnectAsync(apiKey, token)) { }

    private static async Task<WebSocket> ConnectAsync(string apiKey, CancellationToken token)
    {
        var socket = new ClientWebSocket();
        try
        {
            socket.Options.SetRequestHeader("Authorization", $"Bearer {apiKey}");
            await socket.ConnectAsync(Endpoint, token);
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    public async Task<string> TranscribeAsync(
        IAsyncEnumerable<ReadOnlyMemory<byte>> audio,
        Func<string, CancellationToken, Task> onPartial,
        Action<int> onBytesSent,
        CancellationToken cancellationToken = default)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var session = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        var token = session.Token;
        try
        {
            using var socket = await connect(token);
            var buffer = new byte[64 * 1024];
            await ExpectAsync(socket, buffer, "session.created", token);
            await socket.SendAsync(SessionUpdate.AsMemory(), WebSocketMessageType.Text, true, token);
            await ExpectAsync(socket, buffer, "session.updated", token);

            deadline.CancelAfter(TimeSpan.FromSeconds(40));
            await using var chunks = audio.GetAsyncEnumerator(token);
            if (!await chunks.MoveNextAsync())
                return string.Empty;

            // Both operations must finish before the socket, iterator or usage counters are released.
            var upload = UploadAsync(socket, chunks, onBytesSent, token);
            var transcript = ReceiveTranscriptAsync(socket, buffer, onPartial, token);
            var first = await Task.WhenAny(upload, transcript);
            if (!first.IsCompletedSuccessfully)
                await session.CancelAsync();
            else
                deadline.CancelAfter(TimeSpan.FromSeconds(15));

            await Task.WhenAll(upload, transcript);
            return await transcript;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw new TimeoutException("Live transcription timed out.");
        }
    }

    private static async Task UploadAsync(
        WebSocket socket,
        IAsyncEnumerator<ReadOnlyMemory<byte>> chunks,
        Action<int> onBytesSent,
        CancellationToken token)
    {
        var sent = 0;
        do
        {
            token.ThrowIfCancellationRequested();
            var audio = chunks.Current;
            if (audio.IsEmpty || audio.Length % sizeof(short) != 0 ||
                audio.Length > ILiveTranscriptionClient.MaxAudioBytes - sent)
                throw new InvalidDataException("Invalid PCM16 audio.");

            var message = JsonSerializer.SerializeToUtf8Bytes(new { type = "input_audio_buffer.append", audio });
            await socket.SendAsync(message.AsMemory(), WebSocketMessageType.Text, true, token);
            sent += audio.Length;
            onBytesSent(audio.Length);
        } while (await chunks.MoveNextAsync());

        await socket.SendAsync(Commit, WebSocketMessageType.Text, true, token);
    }

    private static async Task<string> ReceiveTranscriptAsync(
        WebSocket socket,
        byte[] buffer,
        Func<string, CancellationToken, Task> onPartial,
        CancellationToken token)
    {
        // Each socket carries one manual turn. Deltas can arrive before the commit acknowledgment.
        var preview = new StringBuilder();
        string? previewId = null;
        string? committedId = null;
        ServerEvent? completion = null;
        while (true)
        {
            var message = await ReceiveAsync(socket, buffer, token);
            if (message.Type is not ("input_audio_buffer.committed" or Delta or Completed or Failed))
                continue;
            if (string.IsNullOrEmpty(message.ItemId))
                throw new InvalidDataException("Missing transcription item ID.");
            if (committedId != null && message.ItemId != committedId)
                continue;

            switch (message.Type)
            {
                case "input_audio_buffer.committed":
                    committedId = message.ItemId;
                    break;
                case Delta when !string.IsNullOrEmpty(message.Delta):
                    if (message.ItemId != previewId)
                    {
                        previewId = message.ItemId;
                        preview.Clear();
                    }
                    if (preview.Length + message.Delta.Length > MaxTranscriptLength)
                        throw new InvalidDataException("Transcription is too long.");
                    await onPartial(preview.Append(message.Delta).ToString(), token);
                    break;
                case Completed:
                    completion = message;
                    break;
                case Failed:
                    throw new InvalidOperationException("Live transcription failed.");
            }

            if (completion != null && completion.ItemId == committedId)
            {
                if (completion.Transcript is null or { Length: > MaxTranscriptLength })
                    throw new InvalidDataException("Invalid final transcription.");
                return completion.Transcript.Trim();
            }
        }
    }

    private static async Task ExpectAsync(WebSocket socket, byte[] buffer, string type, CancellationToken token)
    {
        if ((await ReceiveAsync(socket, buffer, token)).Type != type)
            throw new InvalidDataException("Unexpected transcription session event.");
    }

    private static async Task<ServerEvent> ReceiveAsync(WebSocket socket, byte[] buffer, CancellationToken token)
    {
        var length = 0;
        ValueWebSocketReceiveResult result;
        do
        {
            if (length == buffer.Length)
                throw new InvalidDataException("Transcription event is too large.");
            result = await socket.ReceiveAsync(buffer.AsMemory(length), token);
            if (result.MessageType != WebSocketMessageType.Text)
                throw new InvalidDataException("Transcription stream interrupted.");
            length += result.Count;
        } while (!result.EndOfMessage);

        var message = JsonSerializer.Deserialize<ServerEvent>(buffer.AsSpan(0, length));
        if (message?.Type is null or "error")
            throw new InvalidOperationException("Live transcription unavailable.");
        return message;
    }

    private sealed record ServerEvent(
        [property: JsonPropertyName("type")] string Type,
        [property: JsonPropertyName("item_id")] string? ItemId,
        [property: JsonPropertyName("delta")] string? Delta,
        [property: JsonPropertyName("transcript")] string? Transcript);
}
