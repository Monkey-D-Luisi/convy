using Convy.Infrastructure.Services;
using FluentAssertions;

namespace Convy.Infrastructure.Tests.Services;

public class FirebaseMessagingClientTests
{
    [Fact]
    public void CreateMessage_ForBackgroundDelivery_SetsUtcEventTimeAndPreservesNotification()
    {
        var sentAt = new DateTime(2026, 12, 19, 23, 58, 59, 123, DateTimeKind.Utc);
        var data = new Dictionary<string, string> { ["category"] = "Task" };

        var message = FirebaseMessagingClient.CreateMessage(
            ["device-one", "device-two"], "Task reminder", "Test task", data, sentAt);

        message.Android.Notification.EventTimestamp.Should().Be(sentAt);
        message.Android.Notification.ChannelId.Should().Be("list_updates");
        message.Notification.Title.Should().Be("Task reminder");
        message.Notification.Body.Should().Be("Test task");
        message.Data.Should().BeEquivalentTo(data);
        message.Tokens.Should().Equal("device-one", "device-two");
    }
}
