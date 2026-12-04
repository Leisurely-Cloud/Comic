using System.Collections.Generic;
using System.Threading.Tasks;
using Comic.WinUI.Models;

namespace Comic.WinUI.ViewModels;

public partial class LibraryPageViewModel
{
    internal Task<IReadOnlyList<ExternalLibraryFolder>> GetExternalFoldersAsync() =>
        _backendClient.GetExternalFoldersAsync();

    internal async Task MountExternalFolderAsync(string path)
    {
        await _backendClient.MountExternalFolderAsync(path);
        await SearchAsync();
    }

    internal async Task UnmountExternalFolderAsync(string path)
    {
        await _backendClient.UnmountExternalFolderAsync(path);
        await SearchAsync();
    }
}
