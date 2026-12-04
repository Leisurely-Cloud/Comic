using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Comic.WinUI.Models;

namespace Comic.WinUI.ViewModels;

public partial class LibraryPageViewModel
{
    internal Task RefreshChangedItemsAsync(CancellationToken cancellationToken) =>
        LoadCoreAsync(preserveItems: true, cancellationToken);

    private void UpdateLibraryItems(LibraryListResponse result, bool preserveItems)
    {
        var selectedRoot = preserveItems ? SelectedItem?.RootDir : null;

        if (!preserveItems)
        {
            Items.Clear();
            foreach (var dto in result.Items) Items.Add(BuildLibraryItem(dto));
        }
        else
        {
            var existing = Items.ToDictionary(item => item.RootDir, StringComparer.OrdinalIgnoreCase);
            var desired = result.Items.Select(dto =>
            {
                existing.TryGetValue(dto.RootDir, out var old);
                var progressText = BuildContinueReadingText(dto.RootDir);
                var organizationText = DescribeOrganization(dto.RootDir);
                if (old?.Snapshot == dto && old.ContinueReadingText == progressText &&
                    old.OrganizationText == organizationText) return old;

                var replacement = LibraryItemViewModel.FromDto(dto);
                replacement.ContinueReadingText = progressText;
                replacement.OrganizationText = organizationText;
                replacement.IsMarked = old?.IsMarked ?? false;
                return replacement;
            }).ToArray();

            var retained = desired.ToHashSet();
            for (var index = Items.Count - 1; index >= 0; index--)
                if (!retained.Contains(Items[index])) Items.RemoveAt(index);

            for (var index = 0; index < desired.Length; index++)
            {
                var current = Items.IndexOf(desired[index]);
                if (current < 0) Items.Insert(index, desired[index]);
                else if (current != index) Items.Move(current, index);
            }
        }

        SelectedItem = Items.FirstOrDefault(item => string.Equals(item.RootDir, selectedRoot, StringComparison.OrdinalIgnoreCase))
            ?? Items.FirstOrDefault();
    }

    private LibraryItemViewModel BuildLibraryItem(LibraryItemDto dto)
    {
        var item = LibraryItemViewModel.FromDto(dto);
        item.ContinueReadingText = BuildContinueReadingText(dto.RootDir);
        item.OrganizationText = DescribeOrganization(dto.RootDir);
        return item;
    }
}
