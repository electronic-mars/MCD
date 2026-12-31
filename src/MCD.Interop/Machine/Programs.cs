using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.WindowsAndMessaging;

namespace Mcd.Interop.Machine;

/// <summary>Which programs are running, by file name.</summary>
public static class Programs
{
    /// <summary>
    /// Whether a program runs, however it was started: "game.exe".
    /// </summary>
    /// <remarks>
    /// By the system's own list of processes rather than by opening each one,
    /// which a game behind an anti-cheat refuses.
    /// </remarks>
    public static bool IsRunning(string file)
    {
        Process[] found = Process.GetProcessesByName(Path.GetFileNameWithoutExtension(file));

        foreach (Process process in found)
        {
            process.Dispose();
        }

        return found.Length > 0;
    }

    /// <summary>The files of the programs with a window of their own open now, in order of name.</summary>
    public static unsafe IReadOnlyList<string> WithWindows()
    {
        var ids = new HashSet<uint>();

        GCHandle list = GCHandle.Alloc(ids);

        try
        {
            PInvoke.EnumWindows(&Seen, GCHandle.ToIntPtr(list));
        }
        finally
        {
            list.Free();
        }

        ids.Remove((uint)Environment.ProcessId);

        return
        [
            .. ids.Select(Cores.FileOf)
                .OfType<string>()
                .Where(file => !Always.Contains(file))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Order(StringComparer.CurrentCultureIgnoreCase)
        ];
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static unsafe BOOL Seen(HWND window, LPARAM list)
    {
        if (PInvoke.IsWindowVisible(window)
            && PInvoke.GetWindowTextLength(window) > 0
            && PInvoke.GetWindow(window, GET_WINDOW_CMD.GW_OWNER) == HWND.Null)
        {
            uint id;
            PInvoke.GetWindowThreadProcessId(window, &id);
            ((HashSet<uint>)GCHandle.FromIntPtr(list).Target!).Add(id);
        }

        return true;
    }

    /// <summary>Windows' own, running whether anybody uses them or not: a condition that is always true.</summary>
    private static readonly HashSet<string> Always = new(StringComparer.OrdinalIgnoreCase)
    {
        "explorer.exe", "ApplicationFrameHost.exe", "TextInputHost.exe",
        "SystemSettings.exe", "ShellExperienceHost.exe", "StartMenuExperienceHost.exe",
    };
}
