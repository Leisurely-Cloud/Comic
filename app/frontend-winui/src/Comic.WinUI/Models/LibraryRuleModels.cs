namespace Comic.WinUI.Models;

internal sealed record LibraryShelfRule(string ShelfId, string Author, string Tag, ReadingStatus? ReadingStatus);

internal sealed record LibraryRuleMatch(string Root, string Title, string Author);

internal sealed record LibraryRulePreview(LibraryShelfRule Rule, string ShelfName,
    IReadOnlyList<LibraryRuleMatch> Matches, int AlreadyOnShelf);

internal sealed record LibraryRuleUndoInfo(string Id, string ShelfName, int Count);
