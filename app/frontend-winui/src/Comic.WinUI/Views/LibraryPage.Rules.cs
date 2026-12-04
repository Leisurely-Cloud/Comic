using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Comic.WinUI.Models;
using Comic.WinUI.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Comic.WinUI.Views;

public sealed partial class LibraryPage
{
    private ContentDialog? _rulesDialog;
    private CancellationTokenSource? _rulesRequest;

    private async void OnOrganizeByRuleClick(object sender, RoutedEventArgs e)
    {
        if (_organizationDialogOpen || !CanAcceptArchiveDrop) return;
        using var archiveBlock = BlockArchiveInput();
        using var request = new CancellationTokenSource();
        _rulesRequest = request;
        var token = request.Token;
        _organizationDialogOpen = true;
        var backend = ((App)Application.Current).Services.GetRequiredService<BackendClient>();

        var organization = ViewModel.Organization;
        try
        {
            var shelf = new ComboBox { Header = "目标本地书架", HorizontalAlignment = HorizontalAlignment.Stretch };
            foreach (var entry in organization.GetShelves())
                shelf.Items.Add(new ComboBoxItem { Content = entry.Name, Tag = entry.Id });
            shelf.SelectedIndex = shelf.Items.Count > 0 ? 0 : -1;
            var author = new TextBox { Header = "作者包含", MaxLength = 100, PlaceholderText = "可留空" };
            var tag = new TextBox { Header = "已有标签", MaxLength = 40, PlaceholderText = "精确匹配，可留空" };
            var reading = new ComboBox { Header = "阅读状态", HorizontalAlignment = HorizontalAlignment.Stretch };
            foreach (var label in new[] { "不限", "待读", "在读", "已读" })
                reading.Items.Add(new ComboBoxItem { Content = label });
            reading.SelectedIndex = 0;

            var help = new TextBlock
            {
                Text = shelf.Items.Count == 0 ? "请先在“管理书架”里新建一个目标书架。"
                    : "选择至少一个条件。填写的条件需同时满足，符合的漫画会加入目标书架。",
                TextWrapping = TextWrapping.Wrap,
            };
            var form = new StackPanel { Spacing = 12, MinWidth = 300 };
            form.Children.Add(help);
            form.Children.Add(shelf);
            form.Children.Add(author);
            form.Children.Add(tag);
            form.Children.Add(reading);

            var undo = organization.GetRuleUndo();
            var criteria = OrganizationDialog("按规则整理", form, "预览");
            criteria.IsPrimaryButtonEnabled = shelf.Items.Count > 0;
            criteria.DefaultButton = ContentDialogButton.None;
            if (undo is not null) criteria.SecondaryButtonText = "撤销上次整理";
            criteria.PrimaryButtonClick += (_, args) =>
            {
                if (!string.IsNullOrWhiteSpace(author.Text) || !string.IsNullOrWhiteSpace(tag.Text) || reading.SelectedIndex > 0) return;
                args.Cancel = true;
                help.Text = "请填写作者、标签或选择一个阅读状态。";
            };

            var choice = await ShowRulesDialogAsync(criteria);
            token.ThrowIfCancellationRequested();
            if (choice == ContentDialogResult.Secondary && undo is not null)
            {
                await ConfirmUndoAsync(organization, undo, token);
                return;
            }

            if (choice != ContentDialogResult.Primary || shelf.SelectedItem is not ComboBoxItem { Tag: string shelfId }) return;

            var condition = reading.SelectedIndex > 0 ? (ReadingStatus?)(reading.SelectedIndex - 1) : null;
            ViewModel.LibraryStatus = "正在查找符合条件的漫画…";
            var preview = await backend.PreviewShelfRuleAsync(new(shelfId, author.Text, tag.Text, condition), token);
            token.ThrowIfCancellationRequested();
            ViewModel.LibraryStatus = string.Empty;

            var overview = new TextBlock
            {
                Text = $"将把 {preview.Matches.Count} 部漫画加入“{preview.ShelfName}”。" +
                    (preview.AlreadyOnShelf > 0 ? $"另有 {preview.AlreadyOnShelf} 部已在这个书架。" : string.Empty),
                TextWrapping = TextWrapping.Wrap,
            };
            var details = new StackPanel { Spacing = 12, MinWidth = 300 };
            details.Children.Add(overview);
            if (preview.Matches.Count > 0)
            {
                details.Children.Add(new ListView
                {
                    ItemsSource = preview.Matches.Select(match => match.Author.Length == 0 ? match.Title : $"{match.Title} · {match.Author}").ToArray(),
                    Height = Math.Min(320, preview.Matches.Count * 42),
                    SelectionMode = ListViewSelectionMode.None,
                });
            }
            else
            {
                details.Children.Add(new TextBlock { Text = "没有需要新增的漫画。", TextWrapping = TextWrapping.Wrap });
            }

            var confirm = OrganizationDialog("预览整理结果", details, preview.Matches.Count > 0 ? "加入书架" : string.Empty);
            confirm.DefaultButton = ContentDialogButton.Close;
            if (await ShowRulesDialogAsync(confirm) != ContentDialogResult.Primary) return;
            token.ThrowIfCancellationRequested();
            var count = await backend.ApplyShelfRuleAsync(preview, token);
            token.ThrowIfCancellationRequested();
            await ViewModel.RefreshChangedItemsAsync(token);
            if (_archivePageActive) ViewModel.LibraryStatus = $"已将 {count} 部漫画加入“{preview.ShelfName}”。";
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (_archivePageActive)
            {
                ViewModel.LibraryStatus = string.Empty;
                ViewModel.PageError = ex.Message;
            }
        }
        finally
        {
            _rulesRequest = null;
            _organizationDialogOpen = false;
        }
    }

    private async Task ConfirmUndoAsync(LibraryOrganizationService organization, LibraryRuleUndoInfo undo, CancellationToken token)
    {
        var message = new TextBlock
        {
            Text = $"将解除上次整理为 {undo.Count} 部漫画添加的“{undo.ShelfName}”分类。",
            TextWrapping = TextWrapping.Wrap,
        };
        var confirm = OrganizationDialog("撤销上次规则整理？", message, "撤销");
        confirm.DefaultButton = ContentDialogButton.Close;
        if (await ShowRulesDialogAsync(confirm) != ContentDialogResult.Primary) return;
        token.ThrowIfCancellationRequested();

        var count = await Task.Run(() => organization.UndoRuleAssignment(undo.Id), token);
        token.ThrowIfCancellationRequested();
        await ViewModel.RefreshChangedItemsAsync(token);
        if (_archivePageActive) ViewModel.LibraryStatus = $"已撤销 {count} 部漫画的规则整理。";
    }

    private async Task<ContentDialogResult> ShowRulesDialogAsync(ContentDialog dialog)
    {
        _rulesDialog = dialog;
        try { return await dialog.ShowAsync(); }
        finally { _rulesDialog = null; }
    }
}
