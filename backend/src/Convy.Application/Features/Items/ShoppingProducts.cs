using System.Text.RegularExpressions;
using Convy.Domain.Entities;
using Convy.Domain.Repositories;

namespace Convy.Application.Features.Items;

public static partial class ShoppingProducts
{
    // Older rows can have missing or stale normalized titles. Always compare the display titles.
    public static string Key(string title)
    {
        var words = Words(title);
        for (var i = 0; i < words.Length; i++)
        {
            var word = words[i];
            if (word.Length < 5 || word[^1] != 's' || !word.All(char.IsLetter))
                continue;

            // Limit matching to common regular plurals. Keep sizes, modifiers and numbers.
            if (word.Length >= 6 && word[^4..] is "ones" or "unes" or "ales")
                words[i] = word[..^2];
            else if ("aeiou".Contains(word[^2]))
                words[i] = word[..^1];
        }

        return string.Join(' ', words);
    }

    private static string[] Words(string title)
    {
        var text = title.Normalize().ToLowerInvariant()
            .Replace('á', 'a').Replace('é', 'e').Replace('í', 'i').Replace('ó', 'o').Replace('ú', 'u');
        return WordSeparator().Split(text.Trim());
    }

    // Allow the same shorthand in speech and typing, e.g. "claras huevo" and "claras de huevo".
    // Only skip linking words between letters. Keep qualifiers like "con" and "sin".
    [GeneratedRegex(@"(?<=\p{L})(?:[-‐‑–]|\s+de(?:\s+los|\s+las)?\s+)(?=\p{L})|\s+")]
    private static partial Regex WordSeparator();

    internal static async Task<Dictionary<string, ListItem>> ByTitleAsync(
        this IListItemRepository repository, Guid listId, CancellationToken cancellationToken)
    {
        var current = await repository.GetByListIdAsync(listId, "All", cancellationToken: cancellationToken);
        return current.ToDictionary(item => Key(item.Title), StringComparer.Ordinal);
    }
}
