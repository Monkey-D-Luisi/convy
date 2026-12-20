using Convy.Application.Common.Interfaces;
using Convy.Application.Common.Models;
using Convy.Application.Features.Items.Commands;
using Convy.Application.Features.Tasks.Commands;
using Convy.Domain.Entities;
using Convy.Domain.Repositories;
using Convy.Domain.ValueObjects;
using Convy.Infrastructure.Hubs;
using Convy.Infrastructure.Services;
using FluentAssertions;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Convy.Infrastructure.Tests.Services;

public class HouseholdNotificationServiceTests : IDisposable
{
    private readonly User _actor = new("actor", "Alex", "alex@example.com");
    private readonly Guid _recipient = Guid.NewGuid();
    private readonly Household _household;
    private readonly IHouseholdRepository _households = Substitute.For<IHouseholdRepository>();
    private readonly IHouseholdListRepository _lists = Substitute.For<IHouseholdListRepository>();
    private readonly IUserRepository _users = Substitute.For<IUserRepository>();
    private readonly ICurrentUserService _currentUser = Substitute.For<ICurrentUserService>();
    private readonly IClientProxy _group = Substitute.For<IClientProxy>();
    private readonly PushNotificationBatcher _batcher = new(
        Substitute.For<IServiceScopeFactory>(), Substitute.For<IConfiguration>(), NullLogger<PushNotificationBatcher>.Instance);
    private readonly HouseholdNotificationService _notifications;

    public HouseholdNotificationServiceTests()
    {
        _household = new Household("Home", _recipient);
        _household.AddMember(_actor.Id);
        _currentUser.UserId.Returns(_actor.Id);
        _users.GetByIdAsync(_actor.Id, Arg.Any<CancellationToken>()).Returns(_actor);
        _users.GetByIdsAsync(Arg.Any<IEnumerable<Guid>>(), Arg.Any<CancellationToken>()).Returns([_actor]);
        _households.GetByIdWithMembersAsync(_household.Id, Arg.Any<CancellationToken>()).Returns(_household);
        var hub = Substitute.For<IHubContext<HouseholdHub>>();
        hub.Clients.Group(_household.Id.ToString()).Returns(_group);
        _notifications = new HouseholdNotificationService(hub, Substitute.For<IPushNotificationService>(), _batcher,
            _households, _lists, _users, _currentUser, NullLogger<HouseholdNotificationService>.Instance);
    }

    [Fact]
    public async Task CreateItem_ReaddingPurchasedItemThenRetrying_QueuesOneAdditionForOtherMember()
    {
        var list = ArrangeList(ListType.Shopping);
        var items = Substitute.For<IListItemRepository>();
        var item = new ListItem("Milk", "milk", list.Id, _recipient);
        item.Complete(_recipient);
        items.GetByListIdAsync(list.Id, "All", null, null, null, Arg.Any<CancellationToken>()).Returns([item]);
        items.GetByIdAsync(item.Id, Arg.Any<CancellationToken>()).Returns(item);
        var activity = Substitute.For<IActivityLogger>();
        var create = new CreateItemCommandHandler(items, _lists, _households, _users, _currentUser, _notifications, activity);
        var restore = new UncompleteItemCommandHandler(items, _lists, _households, _users, _currentUser, _notifications, activity);
        var command = new CreateItemCommand(list.Id, " MILK ", null, null, null, null, null);

        var result = await create.Handle(command, CancellationToken.None);
        result.Value.Should().Be(item.Id);
        item.IsCompleted.Should().BeFalse();
        AssertAddition(list, item.Title, NotificationCategory.ItemsAdded, "item");

        (await create.Handle(command, CancellationToken.None)).Value.Should().Be(item.Id);
        (await restore.Handle(new UncompleteItemCommand(list.Id, item.Id), CancellationToken.None)).IsSuccess.Should().BeTrue();

        AssertAddition(list, item.Title, NotificationCategory.ItemsAdded, "item");
        await _group.Received(1).SendCoreAsync("ItemUncompleted", Arg.Any<object?[]>(), Arg.Any<CancellationToken>());
        await _group.DidNotReceive().SendCoreAsync("ItemCreated", Arg.Any<object?[]>(), Arg.Any<CancellationToken>());
        await items.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task UncompleteTask_ReopeningTwice_QueuesOneAdditionForOtherMember()
    {
        var list = ArrangeList(ListType.Tasks);
        var tasks = Substitute.For<ITaskItemRepository>();
        var task = new TaskItem("Water plants", list.Id, _recipient);
        task.Complete(_recipient);
        tasks.GetByIdAsync(task.Id, Arg.Any<CancellationToken>()).Returns(task);
        var handler = new UncompleteTaskCommandHandler(tasks, _lists, _households, _users, _currentUser,
            _notifications, Substitute.For<IActivityLogger>());
        var command = new UncompleteTaskCommand(list.Id, task.Id);

        (await handler.Handle(command, CancellationToken.None)).IsSuccess.Should().BeTrue();
        (await handler.Handle(command, CancellationToken.None)).IsSuccess.Should().BeTrue();

        AssertAddition(list, task.Title, NotificationCategory.TasksAdded, "task");
        await _group.Received(1).SendCoreAsync("TaskUncompleted", Arg.Any<object?[]>(), Arg.Any<CancellationToken>());
        await tasks.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    private HouseholdList ArrangeList(ListType type)
    {
        var list = new HouseholdList("Weekend", type, _household.Id, _recipient);
        _lists.GetByIdAsync(list.Id, Arg.Any<CancellationToken>()).Returns(list);
        return list;
    }

    private void AssertAddition(HouseholdList list, string title, NotificationCategory category, string type)
    {
        _batcher.PendingCount.Should().Be(1);
        var entry = _batcher.GetPendingEntryForTests(_household.Id, list.Id);
        entry.Should().NotBeNull();
        entry!.EntryTitles.Should().Equal(title);
        entry.RecipientUserIds.Should().Equal(_recipient);
        entry.ActorName.Should().Be(_actor.DisplayName);
        entry.ListName.Should().Be(list.Name);
        entry.Category.Should().Be(category);
        entry.Data!["type"].Should().Be(type);
        entry.Data["listId"].Should().Be(list.Id.ToString());
    }

    public void Dispose() => _batcher.Dispose();
}
