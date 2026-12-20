using Convy.Application.Features.Items;
using Convy.Domain.Entities;
using Convy.Domain.Repositories;
using Convy.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Convy.Infrastructure.Repositories;

public class ListItemRepository : IListItemRepository
{
    private readonly ConvyDbContext _context;

    public ListItemRepository(ConvyDbContext context)
    {
        _context = context;
    }

    public async Task<ListItem?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default)
    {
        return await _context.ListItems.FindAsync([id], cancellationToken);
    }

    public async Task<IReadOnlyList<ListItem>> GetByListIdAsync(
        Guid listId,
        string? status = null,
        Guid? createdBy = null,
        DateTime? fromDate = null,
        DateTime? toDate = null,
        CancellationToken cancellationToken = default)
    {
        var rows = await _context.ListItems.AsNoTracking()
            .Where(i => i.ListId == listId && (status != "Pending" || !i.IsCompleted))
            .ToListAsync(cancellationToken);

        // Choose one current row before applying filters so an older purchase cannot resurface.
        var current = rows
            .OrderBy(i => i.IsCompleted)
            .ThenByDescending(ActivityDate)
            .ThenBy(i => i.Id)
            .DistinctBy(i => ShoppingProducts.Key(i.Title));

        if (status is "Completed")
            current = current.Where(i => i.IsCompleted);

        if (createdBy.HasValue)
            current = current.Where(i => i.CreatedBy == createdBy.Value);

        if (fromDate.HasValue)
            current = current.Where(i => i.CreatedAt >= fromDate.Value);

        if (toDate.HasValue)
            current = current.Where(i => i.CreatedAt <= toDate.Value);

        return current.OrderByDescending(ActivityDate).ToList();
    }

    private static DateTime ActivityDate(ListItem item) => item.IsCompleted
        ? item.CompletedAt ?? item.CreatedAt
        : item.ReturnedToPendingAt ?? item.CreatedAt;

    public async Task<IReadOnlyList<ListItem>> SearchByTitleInListAsync(Guid listId, string title, CancellationToken cancellationToken = default)
    {
        var pending = await GetByListIdAsync(listId, "Pending", cancellationToken: cancellationToken);
        var key = ShoppingProducts.Key(title);
        return pending.Where(i => ShoppingProducts.Key(i.Title) == key).ToList();
    }

    public async Task<IReadOnlyList<string>> GetFrequentTitlesAsync(Guid householdId, string? query, int limit = 10, CancellationToken cancellationToken = default)
    {
        var householdListIds = _context.HouseholdLists
            .Where(l => l.HouseholdId == householdId)
            .Select(l => l.Id);

        var titles = await _context.ListItems
            .Where(i => householdListIds.Contains(i.ListId))
            .GroupBy(i => i.Title)
            .Select(g => new { Title = g.Key, Count = g.Count() })
            .ToListAsync(cancellationToken);

        var filter = string.IsNullOrWhiteSpace(query) ? null : ShoppingProducts.Key(query);
        return titles.GroupBy(t => ShoppingProducts.Key(t.Title))
            .Where(g => filter is null || g.Key.Contains(filter, StringComparison.Ordinal))
            .OrderByDescending(g => g.Sum(t => t.Count))
            .ThenBy(g => g.Key, StringComparer.Ordinal)
            .Take(limit)
            .Select(g => g.OrderByDescending(t => t.Count).ThenBy(t => t.Title, StringComparer.Ordinal).First().Title)
            .ToList();
    }

    public async Task AddAsync(ListItem item, CancellationToken cancellationToken = default)
    {
        await _context.ListItems.AddAsync(item, cancellationToken);
    }

    public void Remove(ListItem item)
    {
        _context.ListItems.Remove(item);
    }

    public async Task<List<ListItem>> GetDueRecurringItemsAsync(DateTime asOf, CancellationToken cancellationToken = default)
    {
        return await _context.ListItems
            .Where(i => i.NextDueDate != null && i.NextDueDate <= asOf && i.IsCompleted)
            .ToListAsync(cancellationToken);
    }

    public async Task SaveChangesAsync(CancellationToken cancellationToken = default)
    {
        await _context.SaveChangesAsync(cancellationToken);
    }
}
