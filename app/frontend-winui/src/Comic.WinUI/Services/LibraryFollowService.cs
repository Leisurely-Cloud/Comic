using System.Text.Json;
using System.Text.Json.Serialization;
using Comic.WinUI.Services.Native;

namespace Comic.WinUI.Services;

internal sealed record FollowedManga(string MangaId, string Title)
{
    [JsonIgnore]
    public string DisplayName => $"{Title}  ·  JM{MangaId}";
}

internal sealed class LibraryFollowService
{
    private static readonly JsonSerializerOptions Options = new() { PropertyNameCaseInsensitive = true, WriteIndented = true };
    private readonly object _gate = new();
    private readonly string _path;
    private List<FollowedManga> _items;

    internal LibraryFollowService(string settingsDirectory)
    {
        _path = Path.Combine(settingsDirectory, "library-follows.json");
        _items = AtomicJsonFile.Read<FollowDocument>(_path, Options, IsValid)?.Entries ?? [];
    }

    internal static string? GetMangaId(string? input)
    {
        var id = input is null ? null : JmComicService.ParseMangaId(input).MangaId?.TrimStart('0');
        return id is { Length: > 0 } && id.All(char.IsAsciiDigit) ? id : null;
    }

    internal int Count { get { lock (_gate) return _items.Count; } }

    internal IReadOnlyList<FollowedManga> GetFollows()
    {
        lock (_gate)
            return _items.OrderBy(item => item.Title, StringComparer.CurrentCulture).ToArray();
    }

    internal HashSet<string> GetFollowedIds()
    {
        lock (_gate)
            return _items.Select(item => item.MangaId).ToHashSet(StringComparer.Ordinal);
    }

    internal bool IsFollowing(string mangaId)
    {
        lock (_gate)
            return _items.Any(item => item.MangaId == mangaId);
    }

    internal void SetFollowing(string mangaId, string title, bool following)
    {
        if (GetMangaId(mangaId) != mangaId)
            throw new ArgumentException("缺少可追更的 JM 编号。", nameof(mangaId));

        lock (_gate)
        {
            var existing = _items.FindIndex(item => item.MangaId == mangaId);
            if (following == (existing >= 0)) return;

            var next = new List<FollowedManga>(_items);
            if (following)
                next.Add(new(mangaId, string.IsNullOrWhiteSpace(title) ? $"JM{mangaId}" : title.Trim()));
            else
                next.RemoveAt(existing);
            AtomicJsonFile.Write(_path, new FollowDocument { Entries = next }, Options);
            _items = next;
        }
    }

    internal static bool IsValid(FollowDocument document) =>
        document.Entries is { } items && items.All(item => item is not null && item.MangaId is not null &&
            GetMangaId(item.MangaId) == item.MangaId && !string.IsNullOrWhiteSpace(item.Title)) &&
        items.Select(item => item.MangaId).Distinct(StringComparer.Ordinal).Count() == items.Count;

    internal sealed class FollowDocument
    {
        public List<FollowedManga> Entries { get; set; } = [];
    }
}
