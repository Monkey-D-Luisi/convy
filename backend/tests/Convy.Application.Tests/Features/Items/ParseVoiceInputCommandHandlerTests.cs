using Convy.Application.Common.Interfaces;
using Convy.Application.Common.Models;
using Convy.Application.Features.Items.Commands;
using Convy.Domain.Entities;
using Convy.Domain.Repositories;
using Convy.Domain.ValueObjects;
using FluentAssertions;
using NSubstitute;

namespace Convy.Application.Tests.Features.Items;

public class ParseVoiceAudioCommandHandlerTests
{
    private readonly IHouseholdListRepository _listRepository = Substitute.For<IHouseholdListRepository>();
    private readonly IHouseholdRepository _householdRepository = Substitute.For<IHouseholdRepository>();
    private readonly IVoiceParseEventRepository _voiceParseEventRepository = Substitute.For<IVoiceParseEventRepository>();
    private readonly IOpenAiVoiceCostEstimator _costEstimator = Substitute.For<IOpenAiVoiceCostEstimator>();
    private readonly ICurrentUserService _currentUser = Substitute.For<ICurrentUserService>();
    private readonly IAiVoiceParsingService _voiceParsingService = Substitute.For<IAiVoiceParsingService>();
    private readonly ParseVoiceAudioCommandHandler _handler;
    private readonly Guid _userId = Guid.NewGuid();

    public ParseVoiceAudioCommandHandlerTests()
    {
        _currentUser.UserId.Returns(_userId);
        _handler = new ParseVoiceAudioCommandHandler(
            _listRepository,
            _householdRepository,
            _voiceParseEventRepository,
            _costEstimator,
            _currentUser,
            _voiceParsingService);
    }

    private Guid SetupValidListAndHousehold()
    {
        var household = new Household("Home", _userId);
        var list = new HouseholdList("Shopping", ListType.Shopping, household.Id, _userId);

        _listRepository.GetByIdAsync(list.Id, Arg.Any<CancellationToken>())
            .Returns(list);
        _householdRepository.GetByIdWithMembersAsync(household.Id, Arg.Any<CancellationToken>())
            .Returns(household);

        return list.Id;
    }

    [Fact]
    public async Task Handle_WithValidAudio_ReturnsVoiceParsingResult()
    {
        // Arrange
        var listId = SetupValidListAndHousehold();
        var audio = new MemoryStream([1, 2, 3]);
        var command = new ParseVoiceAudioCommand(listId, audio, "test.m4a");

        var expected = new VoiceParsingResult("milk and bread", [
            new ParsedItemDto("Milk", null, null, null),
            new ParsedItemDto("Bread", null, null, null),
        ]);
        _voiceParsingService
            .ParseAudioAsync(audio, "test.m4a", Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(expected);

        // Act
        var result = await _handler.Handle(command, CancellationToken.None);

        // Assert
        result.IsSuccess.Should().BeTrue();
        result.Value!.Transcription.Should().Be("milk and bread");
        result.Value.Items.Should().HaveCount(2);
    }

    [Fact]
    public async Task Handle_WithValidAudio_RecordsVoiceParseEvent()
    {
        // Arrange
        var listId = SetupValidListAndHousehold();
        var audio = new MemoryStream([1, 2, 3]);
        var telemetry = new VoiceParsingTelemetry(
            VoiceParseStatus.Success,
            AudioDurationSeconds: 2.5,
            ParsedItemsCount: 1,
            InputTokens: 100,
            OutputTokens: 20,
            CachedTokens: 70,
            ReasoningTokens: 2,
            LatencyMs: 812);
        var command = new ParseVoiceAudioCommand(listId, audio, "test.m4a", audio.Length);

        _voiceParsingService
            .ParseAudioAsync(audio, "test.m4a", Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(new VoiceParsingResult("milk", [new ParsedItemDto("Milk", null, null, null)], telemetry));
        _costEstimator.EstimateMicros(telemetry).Returns(42);

        // Act
        var result = await _handler.Handle(command, CancellationToken.None);

        // Assert
        result.IsSuccess.Should().BeTrue();
        await _voiceParseEventRepository.Received(1).AddAsync(
            Arg.Is<VoiceParseEvent>(e =>
                e.UserId == _userId &&
                e.Status == VoiceParseStatus.Success &&
                e.AudioSizeBytes == audio.Length &&
                e.AudioDurationSeconds == 2.5 &&
                e.ParsedItemsCount == 1 &&
                e.InputTokens == 100 &&
                e.EstimatedCostMicros == 42),
            Arg.Any<CancellationToken>());
        await _voiceParseEventRepository.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_WhenLiveRequestDisconnects_RecordsSentDurationAndRethrows()
    {
        var listId = SetupValidListAndHousehold();
        await using var audio = Substitute.For<LivePcmStream>();
        using var request = new CancellationTokenSource();
        var command = new ParseVoiceAudioCommand(listId, audio, LivePcmStream.FileName);
        _voiceParsingService.ParseAudioAsync(audio, LivePcmStream.FileName, Arg.Any<Guid>(), request.Token)
            .Returns(_ =>
            {
                audio.OnBytesSent(12_000);
                request.Cancel();
                return Task.FromCanceled<VoiceParsingResult>(request.Token);
            });
        _costEstimator.EstimateMicros(Arg.Is<VoiceParsingTelemetry>(t =>
            t.Transcription != null && t.Transcription.Model == "gpt-live-transcribe" &&
            t.AudioDurationSeconds == 0.25)).Returns(71);

        var act = () => _handler.Handle(command, request.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        await _voiceParseEventRepository.Received(1).AddAsync(
            Arg.Is<VoiceParseEvent>(e => e.Status == VoiceParseStatus.ProviderError &&
                e.AudioSizeBytes == 12_000 && e.AudioDurationSeconds == 0.25 && e.EstimatedCostMicros == 71 &&
                e.LatencyMs == 0),
            Arg.Is<CancellationToken>(t => t.CanBeCanceled && !t.IsCancellationRequested && t != request.Token));
    }

    [Fact]
    public async Task Handle_WhenListNotFound_ReturnsNotFound()
    {
        // Arrange
        _listRepository.GetByIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns((HouseholdList?)null);

        var command = new ParseVoiceAudioCommand(Guid.NewGuid(), new MemoryStream(), "test.m4a");

        // Act
        var result = await _handler.Handle(command, CancellationToken.None);

        // Assert
        result.IsFailure.Should().BeTrue();
        result.Error!.Code.Should().Be("NotFound");
        await _voiceParsingService.DidNotReceive()
            .ParseAudioAsync(Arg.Any<Stream>(), Arg.Any<string>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_WhenNotMember_ReturnsForbidden()
    {
        // Arrange
        var otherUserId = Guid.NewGuid();
        var household = new Household("Home", otherUserId);
        var list = new HouseholdList("Shopping", ListType.Shopping, household.Id, otherUserId);

        _listRepository.GetByIdAsync(list.Id, Arg.Any<CancellationToken>())
            .Returns(list);
        _householdRepository.GetByIdWithMembersAsync(household.Id, Arg.Any<CancellationToken>())
            .Returns(household);

        var command = new ParseVoiceAudioCommand(list.Id, new MemoryStream(), "test.m4a");

        // Act
        var result = await _handler.Handle(command, CancellationToken.None);

        // Assert
        result.IsFailure.Should().BeTrue();
        result.Error!.Code.Should().Be("Forbidden");
        await _voiceParsingService.DidNotReceive()
            .ParseAudioAsync(Arg.Any<Stream>(), Arg.Any<string>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_CallsServiceWithCorrectHouseholdId()
    {
        // Arrange
        var listId = SetupValidListAndHousehold();
        var audio = new MemoryStream([1, 2, 3]);
        var command = new ParseVoiceAudioCommand(listId, audio, "recording.m4a");

        _voiceParsingService
            .ParseAudioAsync(Arg.Any<Stream>(), Arg.Any<string>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(new VoiceParsingResult("test", []));

        // Act
        await _handler.Handle(command, CancellationToken.None);

        // Assert
        await _voiceParsingService.Received(1)
            .ParseAudioAsync(audio, "recording.m4a", Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }
}
