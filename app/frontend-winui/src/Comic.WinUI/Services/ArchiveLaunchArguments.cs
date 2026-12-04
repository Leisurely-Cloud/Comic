using System.Runtime.InteropServices;
using Comic.WinUI.Services.Native;
using Microsoft.Windows.AppLifecycle;
using Windows.ApplicationModel.Activation;

namespace Comic.WinUI.Services;

internal static class ArchiveLaunchArguments
{
    internal static string? GetPath(string? argument)
    {
        if (string.IsNullOrEmpty(argument) || !Path.IsPathFullyQualified(argument) ||
            !ArchiveReaderService.IsSupportedArchivePath(argument)) return null;

        try { return Path.GetFullPath(argument); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    internal static string? FromActivation(AppActivationArguments args) => args.Data switch
    {
        ILaunchActivatedEventArgs launch => FromCommandLine(launch.Arguments),
        IFileActivatedEventArgs { Files.Count: 1 } file => GetPath(file.Files[0].Path),
        _ => null,
    };

    internal static string? FromCommandLine(string? commandLine)
    {
        if (string.IsNullOrWhiteSpace(commandLine)) return null;

        var arguments = CommandLineToArgv(commandLine, out var count);
        if (arguments == IntPtr.Zero) return null;
        try
        {
            // Unpackaged AppLifecycle launch arguments contain the full Windows command line.
            return count == 2 ? GetPath(Marshal.PtrToStringUni(Marshal.ReadIntPtr(arguments, IntPtr.Size))) : null;
        }
        finally { LocalFree(arguments); }
    }

    [DllImport("shell32.dll", EntryPoint = "CommandLineToArgvW", CharSet = CharSet.Unicode)]
    private static extern IntPtr CommandLineToArgv(string commandLine, out int argumentCount);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);
}
