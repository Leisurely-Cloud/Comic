using Comic.WinUI.Services;
using CommunityToolkit.Mvvm.Input;

namespace Comic.WinUI.ViewModels;

public partial class LibraryPageViewModel
{
    private string? SelectedFollowId => SelectedItem is { IsMounted: false } item
        ? LibraryFollowService.GetMangaId(item.MangaUrl)
        : null;

    public bool CanFollowSelectedManga => SelectedFollowId is not null;
    public string SelectedFollowButtonText =>
        SelectedFollowId is { } id && _backendClient.LibraryFollows.IsFollowing(id) ? "取消关注" : "关注更新";

    [RelayCommand]
    private void ToggleSelectedFollow()
    {
        if (SelectedItem is not { } item || SelectedFollowId is not { } id) return;
        PageError = string.Empty;
        try
        {
            var following = !_backendClient.LibraryFollows.IsFollowing(id);
            _backendClient.LibraryFollows.SetFollowing(id, item.Title, following);
            OnPropertyChanged(nameof(SelectedFollowButtonText));
            LibraryStatus = following ? $"已关注《{item.Title}》的更新。" : $"已取消关注《{item.Title}》。";
        }
        catch (Exception ex)
        {
            PageError = $"保存关注状态失败：{ex.Message}";
        }
    }
}
