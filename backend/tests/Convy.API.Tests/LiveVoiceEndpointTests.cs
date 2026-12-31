using System.Net.WebSockets;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Serialization;
using Convy.API.Endpoints;
using Convy.Application;
using Convy.Application.Common.Interfaces;
using Convy.Application.Features.Items.Commands;
using Convy.Application.Features.Tasks.Commands;
using Convy.Domain.Entities;
using Convy.Domain.Repositories;
using Convy.Domain.ValueObjects;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Convy.API.Tests;

public sealed class LiveVoiceEndpointTests : IAsyncLifetime
{
    private readonly WebApplication _app;
    private readonly IHouseholdListRepository _lists = Substitute.For<IHouseholdListRepository>();
    private readonly IHouseholdRepository _homes = Substitute.For<IHouseholdRepository>();
    private readonly Guid _user = Guid.NewGuid();
    private readonly CancellationTokenSource _deadline = new(TimeSpan.FromSeconds(15));
    private int _calls;

    public LiveVoiceEndpointTests()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        var services = builder.Services;
        services.AddApplication();
        services.AddAuthorization(o => o.AddPolicy("FirebaseOnly", p => p.RequireAuthenticatedUser()));
        services.ConfigureHttpJsonOptions(o => o.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));
        var current = Substitute.For<ICurrentUserService>();
        current.UserId.Returns(_user);
        services.AddSingleton(current);
        services.AddSingleton(_lists);
        services.AddSingleton(_homes);
        services.AddSingleton(Substitute.For<ILiveTranscriptionClient>());
        services.AddSingleton(Substitute.For<IVoiceParseEventRepository>());
        services.AddSingleton(Substitute.For<IOpenAiVoiceCostEstimator>());
        var tasks = Substitute.For<ITaskItemRepository>();
        tasks.GetByListIdAsync(Arg.Any<Guid>(), "All", null, null, null, Arg.Any<CancellationToken>()).Returns([]);
        services.AddSingleton(tasks);

        var shopping = Substitute.For<IAiVoiceParsingService>();
        shopping.ParseAudioAsync(Arg.Any<Stream>(), LivePcmStream.FileName, Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                await ConsumeAsync(call.Arg<Stream>(), call.Arg<CancellationToken>());
                return new VoiceParsingResult("milk", [new ParsedItemDto("Milk", 1, null, null)]);
            });
        services.AddSingleton(shopping);
        var chores = Substitute.For<ITaskVoiceParsingService>();
        chores.ParseAudioAsync(Arg.Any<Stream>(), LivePcmStream.FileName, Arg.Any<Guid>(),
                Arg.Any<IReadOnlyList<TaskVoiceHouseholdMember>>(), "Europe/Madrid",
                DateTimeOffset.Parse("2026-01-01T10:00:00Z"), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                await ConsumeAsync(call.Arg<Stream>(), call.Arg<CancellationToken>());
                return new TaskVoiceParsingResult("clean", [
                    new ParsedTaskDto("Clean", null, null, null, null, TaskPriority.High, null)]);
            });
        services.AddSingleton(chores);
        _app = builder.Build();
        _app.UseWebSockets();
        _app.Use(async (http, next) =>
        {
            http.User = new ClaimsPrincipal(new ClaimsIdentity([], "test"));
            await next();
        });
        _app.UseAuthorization();
        _app.MapGroup("/api/v1/lists/{listId:guid}/items").MapLiveVoice(ListType.Shopping);
        _app.MapGroup("/api/v1/lists/{listId:guid}/tasks").MapLiveVoice(ListType.Tasks);
    }

    private async Task ConsumeAsync(Stream stream, CancellationToken token)
    {
        Interlocked.Increment(ref _calls);
        var audio = Assert.IsType<LiveVoiceSocket>(stream);
        await foreach (var frame in audio.Frames(token))
        {
            if (audio.SentBytes == 0) await audio.PreviewAsync("first", token);
            audio.OnBytesSent(frame.Length);
        }
        Assert.NotNull(audio.TimeSinceCommit);
        Assert.Equal(0.1, audio.SentDuration.TotalSeconds);
    }

    private Task<WebSocket> ConnectAsync(bool tasks = false, bool member = true, bool wrongType = false)
    {
        var home = new Household("Home", member ? _user : Guid.NewGuid());
        var list = new HouseholdList("Test", tasks != wrongType ? ListType.Tasks : ListType.Shopping, home.Id, _user);
        _lists.GetByIdAsync(list.Id, Arg.Any<CancellationToken>()).Returns(list);
        _homes.GetByIdWithMembersAsync(home.Id, Arg.Any<CancellationToken>()).Returns(home);
        var path = tasks ? "tasks/parse-voice/live?timeZoneId=Europe%2FMadrid&now=2026-01-01T10:00:00Z" : "items/parse-voice/live";
        return _app.GetTestServer().CreateWebSocketClient().ConnectAsync(
            new Uri($"ws://localhost/api/v1/lists/{list.Id}/{path}"), _deadline.Token);
    }

    private async Task<JsonElement> ReceiveAsync(WebSocket socket)
    {
        var buffer = new byte[4096];
        var message = await socket.ReceiveAsync(buffer.AsMemory(), _deadline.Token);
        Assert.True(message.EndOfMessage);
        Assert.Equal(WebSocketMessageType.Text, message.MessageType);
        return JsonSerializer.Deserialize<JsonElement>(buffer.AsSpan(0, message.Count));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FragmentedPcm_PreviewsBeforeCommit_AndReturnsOnlySuggestions(bool tasks)
    {
        using var socket = await ConnectAsync(tasks);
        await socket.SendAsync(new byte[1000].AsMemory(), WebSocketMessageType.Binary, false, _deadline.Token);
        await socket.SendAsync(new byte[3800].AsMemory(), WebSocketMessageType.Binary, true, _deadline.Token);
        var preview = await ReceiveAsync(socket);
        Assert.Equal("partial", preview.GetProperty("type").GetString());
        Assert.Equal("first", preview.GetProperty("text").GetString());
        await socket.SendAsync("""{"type":"commit"}"""u8.ToArray().AsMemory(), WebSocketMessageType.Text, true, _deadline.Token);
        var final = await ReceiveAsync(socket);
        Assert.Equal("final", final.GetProperty("type").GetString());
        var data = final.GetProperty("data");
        Assert.False(data.TryGetProperty("telemetry", out _));
        var entry = data.GetProperty(tasks ? "tasks" : "items")[0];
        Assert.Equal(tasks ? "Clean" : "Milk", entry.GetProperty("title").GetString());
        if (tasks) Assert.Equal("High", entry.GetProperty("priority").GetString());
        Assert.Equal(1, _calls);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task ForeignOrWrongList_NeverOpensUpstream(bool tasks, bool wrongType)
    {
        using var socket = await ConnectAsync(tasks, member: wrongType, wrongType: wrongType);
        Assert.Equal("error", (await ReceiveAsync(socket)).GetProperty("type").GetString());
        Assert.Equal(0, _calls);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(101)]
    [InlineData(LivePcmStream.FrameLimit + 2)]
    public async Task InvalidInput_EmitsNoTranscript(int length)
    {
        using var socket = await ConnectAsync();
        if (length == 0)
            await socket.SendAsync("""{"type":"commit"}"""u8.ToArray().AsMemory(), WebSocketMessageType.Text, true, _deadline.Token);
        else
            await socket.SendAsync(new byte[length].AsMemory(), WebSocketMessageType.Binary, true, _deadline.Token);
        Assert.Equal("error", (await ReceiveAsync(socket)).GetProperty("type").GetString());
    }

    public Task InitializeAsync() => _app.StartAsync(_deadline.Token);

    public async Task DisposeAsync()
    {
        await _app.DisposeAsync();
        _deadline.Dispose();
    }
}
