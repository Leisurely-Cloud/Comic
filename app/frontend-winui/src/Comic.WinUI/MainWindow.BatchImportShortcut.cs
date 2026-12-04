using System;
using System.Runtime.InteropServices;
using Comic.WinUI.Services;
using Comic.WinUI.Views;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Xaml;

namespace Comic.WinUI;

public sealed partial class MainWindow
{
    private const uint WmHotKey = 0x0312;
    private const uint ModNoRepeat = 0x4000;
    private const int FirstBatchHotKeyId = 0x4340;
    private const int SecondBatchHotKeyId = 0x4341;
    private int _batchHotKeyId;
    private BatchImportShortcut? _registeredBatchShortcut;
    private bool _openBatchImportWhenReady;

    internal string BatchImportShortcutStatus => _registeredBatchShortcut is { } active ? active.ToString()
        : _applicationSettings.BatchImportHotKey.Length > 0 ? "Windows 未能注册" : "未设置";

    private void RegisterSavedBatchShortcut()
    {
        if (!BatchImportShortcut.TryParse(_applicationSettings.BatchImportHotKey, out var shortcut)) return;
        if (RegisterHotKey(_windowHandle, FirstBatchHotKeyId, shortcut.Modifiers | ModNoRepeat, shortcut.Key))
        {
            _batchHotKeyId = FirstBatchHotKeyId;
            _registeredBatchShortcut = shortcut;
        }
        else
        {
            ((App)Application.Current).Services.GetService<ILogger<MainWindow>>()?
                .LogWarning("Windows 未能注册批量导入快捷键 {Shortcut}。", shortcut);
        }
    }

    internal bool TrySetBatchImportShortcut(BatchImportShortcut? shortcut, out string error)
    {
        error = string.Empty;
        if (shortcut is null || shortcut == _registeredBatchShortcut)
        {
            if (!TryStoreBatchShortcut(shortcut, out error)) return false;
            if (shortcut is null) UnregisterBatchShortcut();
            return true;
        }

        var nextId = _batchHotKeyId == FirstBatchHotKeyId ? SecondBatchHotKeyId : FirstBatchHotKeyId;
        var value = shortcut.Value;
        if (!_mouseNavigationHookInstalled ||
            !RegisterHotKey(_windowHandle, nextId, value.Modifiers | ModNoRepeat, value.Key))
        {
            error = "此组合不可用，可能已被系统或其他应用占用。请试另一组按键。";
            return false;
        }

        if (!TryStoreBatchShortcut(shortcut, out error))
        {
            UnregisterHotKey(_windowHandle, nextId);
            return false;
        }

        UnregisterBatchShortcut();
        _batchHotKeyId = nextId;
        _registeredBatchShortcut = value;
        return true;
    }

    private bool TryStoreBatchShortcut(BatchImportShortcut? shortcut, out string error)
    {
        try
        {
            _applicationSettings.UpdateBatchImportHotKey(shortcut?.ToString() ?? string.Empty);
            error = string.Empty;
            return true;
        }
        catch (Exception ex)
        {
            error = $"保存快捷键失败：{ex.Message}";
            return false;
        }
    }

    private void UnregisterBatchShortcut()
    {
        if (_batchHotKeyId != 0) UnregisterHotKey(_windowHandle, _batchHotKeyId);
        _batchHotKeyId = 0;
        _registeredBatchShortcut = null;
    }

    private void OpenBatchImportFromShortcut()
    {
        if (_windowClosed) return;
        ShowMainWindow();
        if (!_quickSetupOpen && MainFrame.Content is ShellPage shell)
            shell.RequestBatchImport();
        else
            _openBatchImportWhenReady = true;
    }

    [DllImport("user32.dll")]
    private static extern bool RegisterHotKey(nint window, int id, uint modifiers, uint key);

    [DllImport("user32.dll")]
    private static extern bool UnregisterHotKey(nint window, int id);
}
