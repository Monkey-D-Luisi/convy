using System.ClientModel;
using System.ClientModel.Primitives;
using Convy.Infrastructure.Services;
using FluentAssertions;
using NSubstitute;
using OpenAI.Audio;

namespace Convy.Infrastructure.Tests.Services;

public class OpenAiVoiceTranscriptionClientTests
{
    [Fact]
    public void CreateOptions_UsesCurrentModelCompatibleResponseFormat()
    {
        var options = OpenAiVoiceTranscriptionClient.CreateOptions();

        options.ResponseFormat.Should().Be(AudioTranscriptionFormat.Simple);
    }

    [Fact]
    public async Task TranscribeAsync_WithTokenUsageAndNoDuration_PreservesAudioAndTextCounts()
    {
        var client = ClientWithResponse("""
            {"text":"milk","usage":{"type":"tokens","input_tokens":100,"output_tokens":5,"total_tokens":105,
             "input_token_details":{"audio_tokens":80,"text_tokens":20}}}
            """);

        var result = await client.TranscribeAsync(Stream.Null, "example.wav", default);

        result.Duration.Should().BeNull();
        result.Usage.Should().Be(new OpenAiVoiceTokenUsage(100, 5, 105, null, null, 80, 20));
    }

    [Fact]
    public async Task TranscribeAsync_WithDurationInUsage_PreservesProviderSeconds()
    {
        var client = ClientWithResponse("""{"text":"milk","usage":{"type":"duration","seconds":1.5}}""");

        var result = await client.TranscribeAsync(Stream.Null, "example.wav", default);

        result.Duration.Should().Be(TimeSpan.FromSeconds(1.5));
        result.Usage.Should().BeNull();
    }

    private static OpenAiVoiceTranscriptionClient ClientWithResponse(string json)
    {
        var audio = Substitute.For<AudioClient>();
        var transcription = ModelReaderWriter.Read<AudioTranscription>(BinaryData.FromString(json))!;
        var response = ClientResult.FromValue(transcription, Substitute.For<PipelineResponse>());
        audio.TranscribeAudioAsync(Arg.Any<Stream>(), Arg.Any<string>(), Arg.Any<AudioTranscriptionOptions>(),
            Arg.Any<CancellationToken>()).Returns(response);
        return new OpenAiVoiceTranscriptionClient(audio, new("gpt-4o-mini-transcribe", "gpt-6-luna"));
    }
}
