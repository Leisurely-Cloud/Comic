using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Comic.WinUI.ViewModels;

public partial class LibraryPageViewModel
{
    private const int PreviewPageLimit = 3;

    internal Task<string[]> GetPreviewPagesAsync(string root, CancellationToken cancellationToken) =>
        Task.Run(async () =>
        {
            var contents = await _backendClient.GetReaderChaptersAsync(root, cancellationToken);
            var firstChapter = contents.Chapters.FirstOrDefault(chapter => chapter.ImageCount > 0);
            if (firstChapter is null) return Array.Empty<string>();

            var pages = await _backendClient.GetChapterImagesAsync(root, firstChapter.DirName, cancellationToken);
            return pages.Images.Take(PreviewPageLimit).ToArray();
        }, cancellationToken);

    internal Task<byte[]> GetPreviewImageAsync(string path, CancellationToken cancellationToken) =>
        _backendClient.GetImageBytesAsync(path, cancellationToken);
}
