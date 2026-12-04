using Comic.WinUI.Models;

namespace Comic.WinUI.Services;

public sealed partial class LibraryOrganizationService
{
    internal LibraryRuleUndoInfo? GetRuleUndo()
    {
        lock (_gate)
        {
            if (_document.LastRuleAssignment is not { } assignment) return null;
            var shelf = _document.Shelves.FirstOrDefault(item => item.Id == assignment.ShelfId);
            return shelf is null ? null : new(assignment.Id, shelf.Name, assignment.Manga.Length);
        }
    }

    internal int AddRuleMatchesToShelf(string shelfId, IReadOnlyList<string> roots)
    {
        lock (_gate)
        {
            if (!_document.Shelves.Any(shelf => shelf.Id == shelfId))
                throw new InvalidOperationException("目标书架已不存在，请重新预览。");

            var keys = roots.Select(PersonalLibraryIdentity.Normalize)
                .Where(key => key.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            var existing = _document.Books.ToLookup(book => book.Manga, StringComparer.OrdinalIgnoreCase);
            var additions = new List<LocalBookOrganization>();
            foreach (var key in keys)
            {
                var book = existing[key].FirstOrDefault();
                if (book?.ShelfIds.Contains(shelfId) == true)
                    throw new InvalidOperationException("书架已有变化，请重新预览。");
                additions.Add(new(key, [.. book?.ShelfIds ?? [], shelfId], book?.Tags ?? []));
            }

            if (additions.Count == 0) return 0;
            var replacing = additions.Select(book => book.Manga).ToHashSet(StringComparer.OrdinalIgnoreCase);
            Commit(new OrganizationDocument
            {
                Shelves = _document.Shelves,
                Books = _document.Books.Where(book => !replacing.Contains(book.Manga)).Concat(additions).ToList(),
                LastRuleAssignment = new(Guid.NewGuid().ToString("N"), shelfId, additions.Select(book => book.Manga).ToArray()),
            });
            return additions.Count;
        }
    }

    internal int UndoRuleAssignment(string assignmentId)
    {
        lock (_gate)
        {
            var assignment = _document.LastRuleAssignment;
            if (assignment is null || assignment.Id != assignmentId)
                throw new InvalidOperationException("整理记录已有变化，请重新打开规则整理。");

            var keys = assignment.Manga.ToHashSet(StringComparer.OrdinalIgnoreCase);
            Commit(new OrganizationDocument
            {
                Shelves = _document.Shelves,
                Books = _document.Books.Select(book => keys.Contains(book.Manga)
                    ? book with { ShelfIds = book.ShelfIds.Where(id => id != assignment.ShelfId).ToArray() }
                    : book).ToList(),
            });
            return keys.Count;
        }
    }

    private RuleAssignment? PreserveUndoOutside(IEnumerable<string> changedManga)
    {
        if (_document.LastRuleAssignment is not { } assignment) return null;
        var keys = changedManga.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var remaining = assignment.Manga.Where(root => !keys.Contains(root)).ToArray();
        return remaining.Length == 0 ? null : assignment with { Manga = remaining };
    }

    internal sealed record RuleAssignment(string Id, string ShelfId, string[] Manga);
}
