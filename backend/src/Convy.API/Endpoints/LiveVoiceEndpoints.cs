using System.Net.WebSockets;
using System.Text.Json;
using Convy.Application.Common.Interfaces;
using Convy.Application.Features.Items.Commands;
using Convy.Application.Features.Tasks.Commands;
using Convy.Domain.ValueObjects;
using MediatR;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.Extensions.Options;

namespace Convy.API.Endpoints;

internal static class LiveVoiceEndpoints
{
    public static void MapLiveVoice(this RouteGroupBuilder group, ListType listType)
    {
        group.MapGet("/parse-voice/live", (Guid listId, HttpContext context, IMediator mediator,
            IOptions<JsonOptions> options, ILogger<LiveVoiceSocket> logger) =>
                RunAsync(listId, listType, context, mediator, options.Value.SerializerOptions, logger))
            .RequireAuthorization("FirebaseOnly")
            .RequireRateLimiting("live-voice")
            .ExcludeFromDescription();
    }

    private static async Task<IResult> RunAsync(Guid listId, ListType listType, HttpContext context,
        IMediator mediator, JsonSerializerOptions json, ILogger logger)
    {
        if (!context.WebSockets.IsWebSocketRequest)
            return Results.BadRequest();
        if (context.RequestServices.GetService<ILiveTranscriptionClient>() is null)
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);

        var zone = context.Request.Query["timeZoneId"].ToString();
        var now = DateTimeOffset.UtcNow;
        if (listType == ListType.Tasks &&
            (string.IsNullOrWhiteSpace(zone) || zone.Length > 100 ||
             !DateTimeOffset.TryParse(context.Request.Query["now"], out now)))
            return Results.BadRequest();

        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        lifetime.CancelAfter(TimeSpan.FromSeconds(45));
        var token = lifetime.Token;
        using var socket = await context.WebSockets.AcceptWebSocketAsync();
        await using var audio = new LiveVoiceSocket(socket, json);
        try
        {
            // The same handlers as multipart check the list type and household before any upstream call.
            object? data = null;
            if (listType == ListType.Tasks)
            {
                var response = await mediator.Send(new ParseTaskVoiceAudioCommand(
                    listId, audio, LivePcmStream.FileName, zone, now), token);
                if (response.IsSuccess) data = response.Value;
            }
            else
            {
                var response = await mediator.Send(new ParseVoiceAudioCommand(listId, audio, LivePcmStream.FileName), token);
                if (response.IsSuccess)
                    data = new VoiceParseResponse(response.Value!.Transcription, response.Value.Items);
            }

            if (data is not null)
            {
                await audio.SendAsync(new { type = "final", data }, token);
                logger.LogInformation("Live voice completed listType={ListType} bytes={AudioBytes} afterCommitMs={AfterCommitMs}",
                    listType, audio.SentBytes, audio.TimeSinceCommit?.TotalMilliseconds);
            }
            else
            {
                await audio.SendAsync(new { type = "error" }, token);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning("Live voice ended listType={ListType} exceptionType={ExceptionType} bytes={AudioBytes}",
                listType, ex.GetType().Name, audio.SentBytes);
            if (socket.State == WebSocketState.Open && !token.IsCancellationRequested)
            {
                try { await audio.SendAsync(new { type = "error" }, token); }
                catch (Exception sendError) when (sendError is WebSocketException or OperationCanceledException) { }
            }
        }
        finally
        {
            if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                using var closing = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                try { await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, closing.Token); }
                catch (Exception closeError) when (closeError is WebSocketException or OperationCanceledException) { }
            }
        }
        return Results.Empty;
    }
}

internal sealed class LiveVoiceSocket(WebSocket socket, JsonSerializerOptions json) : LivePcmStream
{
    private int _bytes;
    private int _messages;
    private bool _committed;

    public override Task PreviewAsync(string text, CancellationToken cancellationToken) =>
        SendAsync(new { type = "partial", text }, cancellationToken);

    public Task SendAsync(object message, CancellationToken cancellationToken) =>
        socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(message, json).AsMemory(),
            WebSocketMessageType.Text, true, cancellationToken).AsTask();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (_committed || buffer.IsEmpty) return 0;
        var count = 0;
        ValueWebSocketReceiveResult result;
        do
        {
            if (count == buffer.Length || ++_messages > 2048)
                throw new InvalidDataException("Too many frames or message too large.");
            result = await socket.ReceiveAsync(buffer[count..], cancellationToken);
            if (result.MessageType == WebSocketMessageType.Close)
                throw new OperationCanceledException("Voice client disconnected.", cancellationToken);
            count += result.Count;
        } while (!result.EndOfMessage);

        if (result.MessageType == WebSocketMessageType.Text)
        {
            if (count > 128 || _bytes < ILiveTranscriptionClient.BytesPerSecond / 10)
                throw new InvalidDataException("Invalid commit.");
            using var command = JsonDocument.Parse(buffer[..count]);
            if (command.RootElement.GetProperty("type").GetString() != "commit")
                throw new InvalidDataException("Expected commit.");
            _committed = true;
            return 0;
        }

        if (count == 0 || count % 2 != 0 || count > FrameLimit || (_bytes += count) > ILiveTranscriptionClient.MaxAudioBytes)
            throw new InvalidDataException("Invalid PCM frame or recording too long.");
        return count;
    }
}
