using Comic.WinUI.Models;

namespace Comic.WinUI.Services;

public sealed partial class BackendClient
{
    internal Task<LibraryRulePreview> PreviewShelfRuleAsync(LibraryShelfRule rule, CancellationToken cancellationToken = default) =>
        Task.Run(() => BuildShelfRulePreview(rule, cancellationToken), cancellationToken);

    internal Task<int> ApplyShelfRuleAsync(LibraryRulePreview preview, CancellationToken cancellationToken = default) =>
        Task.Run(() =>
        {
            var current = BuildShelfRulePreview(preview.Rule, cancellationToken);
            var expected = preview.Matches.Select(item => item.Root).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (!expected.SetEquals(current.Matches.Select(item => item.Root)))
                throw new InvalidOperationException("符合规则的漫画已有变化，请重新预览。");

            cancellationToken.ThrowIfCancellationRequested();
            return LibraryOrganization.AddRuleMatchesToShelf(current.Rule.ShelfId, current.Matches.Select(item => item.Root).ToArray());
        }, cancellationToken);

    private LibraryRulePreview BuildShelfRulePreview(LibraryShelfRule rule, CancellationToken cancellationToken)
    {
        rule = rule with { Author = rule.Author.Trim(), Tag = rule.Tag.Trim() };
        if (rule.Author.Length == 0 && rule.Tag.Length == 0 && rule.ReadingStatus is null)
            throw new ArgumentException("请至少输入一个整理条件。");
        var shelf = LibraryOrganization.GetShelves().FirstOrDefault(item => item.Id == rule.ShelfId)
            ?? throw new ArgumentException("请先选择一个目标书架。");

        var hasTag = LibraryOrganization.CreateFilter(null, rule.Tag);
        var hasShelf = LibraryOrganization.CreateFilter(shelf.Id, null);
        var matches = new List<LibraryRuleMatch>();
        var alreadyOnShelf = 0;
        foreach (var entry in _library.EnumerateLibraryEntries(cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (rule.Author.Length > 0 && !entry.Author.Contains(rule.Author, StringComparison.OrdinalIgnoreCase) ||
                !hasTag(entry.RootDirectory) ||
                rule.ReadingStatus is { } status &&
                (_readingProgress?.GetReadingStatus(entry.RootDirectory) ?? ReadingStatus.ToRead) != status) continue;

            if (hasShelf(entry.RootDirectory)) alreadyOnShelf++;
            else matches.Add(new(entry.RootDirectory, entry.Title, entry.Author));
        }

        return new(rule, shelf.Name, matches.OrderBy(item => item.Title, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(item => item.Root, StringComparer.OrdinalIgnoreCase).ToArray(), alreadyOnShelf);
    }
}
