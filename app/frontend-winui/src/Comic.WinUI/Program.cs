using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Comic.WinUI.Services;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.Windows.AppLifecycle;

namespace Comic.WinUI;

internal static class Program
{
    private static readonly ConcurrentQueue<string?> RedirectedLaunches = new();
    private static DispatcherQueue? _dispatcher;
    private static App? _app;
    private static AppInstance? _primaryInstance;

    [STAThread]
    private static void Main(string[] args)
    {
        WinRT.ComWrappersSupport.InitializeComWrappers();
        if (!Task.Run(RegisterOrRedirectAsync).GetAwaiter().GetResult()) return;

        var archive = args.Length == 1 ? ArchiveLaunchArguments.GetPath(args[0]) : null;
        Application.Start(_ =>
        {
            var dispatcher = DispatcherQueue.GetForCurrentThread();
            SynchronizationContext.SetSynchronizationContext(new DispatcherQueueSynchronizationContext(dispatcher));
            _app = new App(archive);
            Volatile.Write(ref _dispatcher, dispatcher);
            dispatcher.TryEnqueue(DrainLaunches);
        });
        if (_primaryInstance is not null) _primaryInstance.Activated -= OnRedirected;
    }

    private static async Task<bool> RegisterOrRedirectAsync()
    {
        AppInstance instance;
        try
        {
            var settingsPath = Path.TrimEndingDirectorySeparator(ApplicationSettingsService.ResolveSettingsDirectory())
                .ToUpperInvariant();
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(settingsPath)));
            instance = AppInstance.FindOrRegisterForKey($"Comic.WinUI.{hash}");
        }
        catch (COMException ex)
        {
            Trace.TraceWarning("无法注册应用实例：{0}", ex.Message);
            return true;
        }

        if (instance.IsCurrent)
        {
            _primaryInstance = instance;
            instance.Activated += OnRedirected;
            return true;
        }

        try
        {
            AllowSetForegroundWindow(instance.ProcessId);
            await instance.RedirectActivationToAsync(AppInstance.GetCurrent().GetActivatedEventArgs());
        }
        catch (COMException ex)
        {
            Trace.TraceWarning("无法将启动请求交给现有窗口：{0}", ex.Message);
        }
        return false;
    }

    private static void OnRedirected(object? sender, AppActivationArguments args)
    {
        RedirectedLaunches.Enqueue(ArchiveLaunchArguments.FromActivation(args));
        Volatile.Read(ref _dispatcher)?.TryEnqueue(DrainLaunches);
    }

    private static void DrainLaunches()
    {
        while (RedirectedLaunches.TryDequeue(out var path))
            _app?.HandleRedirectedLaunch(path);
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AllowSetForegroundWindow(uint processId);
}
