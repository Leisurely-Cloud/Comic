using System;
using System.Runtime.InteropServices;

namespace Comic.WinUI.Services;

internal sealed class WindowsTrayIcon(nint window, uint callbackMessage, string iconPath) : IDisposable
{
    private const uint Add = 0;
    private const uint Modify = 1;
    private const uint Delete = 2;
    private const uint SetVersion = 4;
    private const uint Message = 0x01;
    private const uint Icon = 0x02;
    private const uint Tip = 0x04;
    private const uint Info = 0x10;
    private const uint ShowTip = 0x80;

    internal const uint Select = 0x0400;
    internal const uint KeySelect = 0x0401;
    internal const uint BalloonHidden = 0x0403;
    internal const uint BalloonTimedOut = 0x0404;
    internal const uint BalloonClicked = 0x0405;
    internal const uint ContextMenu = 0x007B;

    private nint _icon;
    private bool _created;
    private bool _ownsIcon;
    private string _tooltip = string.Empty;

    public bool EnsureCreated(string tooltip)
    {
        if (_created)
        {
            if (_tooltip == tooltip) return true;
            var update = CreateData(Tip | ShowTip);
            update.Tooltip = tooltip;
            if (ShellNotifyIcon(Modify, ref update))
            {
                _tooltip = tooltip;
                return true;
            }
            _created = false;
        }

        // LR_LOADFROMFILE | LR_DEFAULTSIZE
        if (_icon == 0)
        {
            _icon = LoadImage(0, iconPath, 1, 0, 0, 0x50);
            _ownsIcon = _icon != 0;
            if (_icon == 0) _icon = LoadIcon(0, new IntPtr(32512));
        }
        var data = CreateData(Message | Icon | Tip | ShowTip);
        data.Icon = _icon;
        data.Tooltip = tooltip;
        if (!ShellNotifyIcon(Add, ref data)) return false;

        _created = true;
        _tooltip = tooltip;
        data.VersionOrTimeout = 4;
        if (ShellNotifyIcon(SetVersion, ref data)) return true;
        Remove();
        return false;
    }

    public bool Notify(string title, string message)
    {
        var data = CreateData(Info);
        data.InfoTitle = title;
        data.Info = message;
        data.InfoFlags = 0x81; // NIIF_INFO | NIIF_RESPECT_QUIET_TIME
        return _created && ShellNotifyIcon(Modify, ref data);
    }

    public void OnExplorerRestarted() => _created = false;

    public void Remove()
    {
        if (!_created) return;
        var data = CreateData(0);
        ShellNotifyIcon(Delete, ref data);
        _created = false;
    }

    public void Dispose()
    {
        Remove();
        // LoadIcon returns a shared fallback; only an icon loaded from a file is owned.
        if (_ownsIcon) DestroyIcon(_icon);
        _icon = 0;
    }

    public uint ShowMenu(string summary, bool canPause)
    {
        var menu = CreatePopupMenu();
        if (menu == 0) return 0;
        try
        {
            AppendMenu(menu, 0x0001, 0, summary);
            AppendMenu(menu, 0x0800, 0, null);
            AppendMenu(menu, 0, 1, "查看下载任务");
            AppendMenu(menu, canPause ? 0u : 0x0001u, 2, "暂停正在下载的任务");
            AppendMenu(menu, 0, 3, "打开下载目录");
            AppendMenu(menu, 0x0800, 0, null);
            AppendMenu(menu, 0, 4, "退出");
            if (!GetCursorPos(out var point)) return 0;
            SetForegroundWindow(window);
            // TPM_RETURNCMD | TPM_RIGHTBUTTON
            var choice = TrackPopupMenuEx(menu, 0x0102, point.X, point.Y, window, 0);
            PostMessage(window, 0, 0, 0);
            return choice;
        }
        finally { DestroyMenu(menu); }
    }

    private NotifyIconData CreateData(uint flags) => new()
    {
        Size = (uint)Marshal.SizeOf<NotifyIconData>(),
        Window = window,
        Id = 1,
        Flags = flags,
        CallbackMessage = callbackMessage,
        Tooltip = string.Empty,
        Info = string.Empty,
        InfoTitle = string.Empty,
    };

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NotifyIconData
    {
        public uint Size;
        public nint Window;
        public uint Id;
        public uint Flags;
        public uint CallbackMessage;
        public nint Icon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Tooltip;
        public uint State;
        public uint StateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string Info;
        public uint VersionOrTimeout;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string InfoTitle;
        public uint InfoFlags;
        public Guid ItemGuid;
        public nint BalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Point { public int X; public int Y; }

    [DllImport("shell32.dll", EntryPoint = "Shell_NotifyIconW")]
    private static extern bool ShellNotifyIcon(uint operation, ref NotifyIconData data);

    [DllImport("user32.dll", EntryPoint = "LoadImageW", CharSet = CharSet.Unicode)]
    private static extern nint LoadImage(nint instance, string name, uint type, int width, int height, uint flags);

    [DllImport("user32.dll", EntryPoint = "LoadIconW")]
    private static extern nint LoadIcon(nint instance, nint name);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(nint icon);

    [DllImport("user32.dll")]
    private static extern nint CreatePopupMenu();

    [DllImport("user32.dll")]
    private static extern bool DestroyMenu(nint menu);

    [DllImport("user32.dll", EntryPoint = "AppendMenuW", CharSet = CharSet.Unicode)]
    private static extern bool AppendMenu(nint menu, uint flags, nuint id, string? text);

    [DllImport("user32.dll")]
    private static extern uint TrackPopupMenuEx(nint menu, uint flags, int x, int y, nint window, nint parameters);

    [DllImport("user32.dll", EntryPoint = "PostMessageW")]
    private static extern bool PostMessage(nint window, uint message, nuint wParam, nint lParam);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out Point point);

    [DllImport("user32.dll")]
    internal static extern bool SetForegroundWindow(nint window);
}
