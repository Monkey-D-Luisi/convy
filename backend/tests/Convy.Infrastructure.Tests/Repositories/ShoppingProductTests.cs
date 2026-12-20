using Convy.Application.Common.Interfaces;
using Convy.Application.Common.Services;
using Convy.Application.Features.Items.Commands;
using Convy.Application.Features.Items.DTOs;
using Convy.Domain.Entities;
using Convy.Domain.Repositories;
using Convy.Domain.ValueObjects;
using Convy.Infrastructure.Persistence;
using Convy.Infrastructure.Repositories;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using NSubstitute;

namespace Convy.Infrastructure.Tests.Repositories;

public class ShoppingProductTests : IDisposable
{
    private readonly ConvyDbContext _db = new(new DbContextOptionsBuilder<ConvyDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
    private readonly Guid _actor = Guid.NewGuid();
    private readonly HouseholdList _list;
    private readonly ListItemRepository _items;
    private readonly IHouseholdListRepository _lists = Substitute.For<IHouseholdListRepository>();
    private readonly IHouseholdRepository _homes = Substitute.For<IHouseholdRepository>();
    private readonly IUserRepository _users = Substitute.For<IUserRepository>();
    private readonly ICurrentUserService _current = Substitute.For<ICurrentUserService>();
    private readonly IHouseholdNotificationService _push = Substitute.For<IHouseholdNotificationService>();
    private readonly IActivityLogger _log = Substitute.For<IActivityLogger>();

    public ShoppingProductTests()
    {
        var home = new Household("Home", _actor);
        _list = new HouseholdList("Shopping", ListType.Shopping, home.Id, _actor);
        _db.HouseholdLists.Add(_list);
        _items = new ListItemRepository(_db);
        _current.UserId.Returns(_actor);
        _lists.GetByIdAsync(_list.Id, default).Returns(_list);
        _homes.GetByIdWithMembersAsync(home.Id, default).Returns(home);
        _users.GetByIdAsync(_actor, default).Returns(new User("test", "Test", "test@example.com"));
    }

    [Fact]
    public async Task CurrentList_PrefersPendingBeforeFilteringAndKeepsHistoryAcrossLists()
    {
        var older = new ListItem("CAFÉ", "legacy", _list.Id, _actor);
        var pending = new ListItem("Cafe", _list.Id, _actor, 2, "kg", "Ground");
        var otherList = new ListItem("Café", Guid.NewGuid(), _actor);
        older.Complete(_actor);
        _db.AddRange(older, pending, otherList);
        await _db.SaveChangesAsync();

        (await _items.GetByListIdAsync(_list.Id)).Should().ContainSingle().Which.Id.Should().Be(pending.Id);
        (await _items.GetByListIdAsync(_list.Id, "Completed")).Should().BeEmpty();
        (await _items.GetByListIdAsync(otherList.ListId)).Should().ContainSingle();
        (await _items.SearchByTitleInListAsync(_list.Id, "  cafés ")).Should().ContainSingle();
        (await _items.SearchByTitleInListAsync(_list.Id, "caf")).Should().BeEmpty();
        (await _items.GetFrequentTitlesAsync(_list.HouseholdId, null)).Should().ContainSingle();
        (await _db.ListItems.CountAsync()).Should().Be(3);
    }

    [Fact]
    public async Task ManualThenVoiceThenSmart_ReusesMostRecentPurchaseAndNotifiesOnce()
    {
        var older = new ListItem("Aguacates", _list.Id, _actor);
        var recent = new ListItem("Aguacate", "legacy", _list.Id, _actor, 2, "kg", "Ripe");
        older.Complete(_actor);
        recent.Complete(_actor);
        _db.AddRange(older, recent);
        _db.Entry(older).Property(i => i.CompletedAt).CurrentValue = DateTime.UtcNow.AddDays(-1);
        await _db.SaveChangesAsync();
        var manual = new CreateItemCommandHandler(_items, _lists, _homes, _users, _current, _push, _log);
        var batch = new BatchCreateItemsCommandHandler(_items, _lists, _homes, _users, _current, _push, _log);
        var smart = new SmartBatchCreateItemsCommandHandler(_items, _lists, _homes, _users, _current, _push, _log, new UserFacingTextNormalizer());

        var first = await manual.Handle(new(_list.Id, " AGUACATES ", null, null, null, null, null), default);
        var second = await batch.Handle(new(_list.Id, [new("aguacate", null, null, null)], ItemCreationSource.Voice), default);
        var third = await smart.Handle(new(_list.Id, [new("Aguacates", null, null, null)], ItemCreationSource.Mcp), default);

        first.Value.Should().Be(recent.Id);
        second.Value!.CreatedIds.Should().BeEmpty();
        third.Value!.Reused.Should().ContainSingle().Which.Id.Should().Be(recent.Id);
        recent.Note.Should().Be("Ripe");
        recent.Quantity.Should().Be(2);
        (await _db.ListItems.CountAsync()).Should().Be(2);
        (await _db.ListItems.CountAsync(i => !i.IsCompleted)).Should().Be(1);
        await _push.Received(1).NotifyItemUncompleted(_list.HouseholdId, Arg.Any<ListItemDto>(), default);
        await _push.DidNotReceive().NotifyItemCreated(_list.HouseholdId, Arg.Any<ListItemDto>(), default);
    }

    [Fact]
    public async Task Batch_CollapsesVariantsButPreservesDifferentProductsAndSizes()
    {
        var titles = new[] { "Cereal", "Cereales", "Salmón", "Salmones", "Coca-Cola", "COCA   COLA", "Coca-Cola Zero", "Tortilla de patata",
            "Tortillas de patatas", "Leche", "Leche sin lactosa", "Leche 1L", "Leche 2L", "Piña", "Pina" };
        var batch = new BatchCreateItemsCommandHandler(_items, _lists, _homes, _users, _current, _push, _log);

        var result = await batch.Handle(new(_list.Id, titles.Select(t => new BatchItemDto(t, null, null, null)).ToList()), default);

        result.Value!.CreatedIds.Should().HaveCount(11);
        (await _db.ListItems.CountAsync()).Should().Be(11);
    }

    [Fact]
    public async Task Batch_OmittedLinkingWordsReuseThePurchaseButDifferentQualifiersStaySeparate()
    {
        var existing = new ListItem("Claras huevos", _list.Id, _actor);
        existing.Complete(_actor);
        _db.Add(existing);
        await _db.SaveChangesAsync();
        var titles = new[] { "Claras de huevos", "Claras de huevo", "Huevos de los blandos", "Huevos blandos",
            "Huevos duros", "Jabón de cocina", "Jabón de platos", "Leche con lactosa", "Leche sin lactosa" };
        var batch = new BatchCreateItemsCommandHandler(_items, _lists, _homes, _users, _current, _push, _log);

        var result = await batch.Handle(new(_list.Id, titles.Select(t => new BatchItemDto(t, null, null, null)).ToList()), default);

        existing.IsCompleted.Should().BeFalse();
        result.Value!.CreatedIds.Should().HaveCount(6);
        (await _db.ListItems.CountAsync()).Should().Be(7);
        await _push.Received(1).NotifyItemUncompleted(_list.HouseholdId, Arg.Any<ListItemDto>(), default);
    }

    [Fact]
    public async Task Rename_ToExistingPurchaseIsRejectedWithoutChangingEitherRow()
    {
        var bread = new ListItem("Pan", _list.Id, _actor);
        var milk = new ListItem("Leche", _list.Id, _actor);
        milk.Complete(_actor);
        _db.AddRange(bread, milk);
        await _db.SaveChangesAsync();
        var edit = new UpdateItemCommandHandler(_items, _lists, _homes, _users, _current, _push, _log);

        var result = await edit.Handle(new(_list.Id, bread.Id, "LECHE", null, null, null, null, null), default);

        result.IsFailure.Should().BeTrue();
        result.Error!.Code.Should().Be("Conflict");
        bread.Title.Should().Be("Pan");
        milk.IsCompleted.Should().BeTrue();
    }

    [Fact]
    public async Task ReopeningTwoHistoricalIdsAndRetryingTheOther_ProducesOnePendingProduct()
    {
        var first = new ListItem("Lentejas", _list.Id, _actor);
        var second = new ListItem("Lenteja", _list.Id, _actor);
        first.Complete(_actor);
        second.Complete(_actor);
        _db.AddRange(first, second);
        await _db.SaveChangesAsync();
        var batch = new UpdateShoppingItemsStatusCommandHandler(_items, _lists, _homes, _users, _current, _push, _log);
        var manual = new UncompleteItemCommandHandler(_items, _lists, _homes, _users, _current, _push, _log);

        var result = await batch.Handle(new(_list.Id, [first.Id, second.Id], SmartItemStatus.Pending), default);
        await manual.Handle(new(_list.Id, second.Id), default);

        result.Value!.Uncompleted.Should().ContainSingle();
        (await _db.ListItems.CountAsync(i => !i.IsCompleted)).Should().Be(1);
        await _push.Received(1).NotifyItemUncompleted(_list.HouseholdId, Arg.Any<ListItemDto>(), default);
    }

    public void Dispose() => _db.Dispose();
}
