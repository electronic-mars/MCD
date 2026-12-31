using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Graphics.Dwm;
using Windows.Win32.UI.WindowsAndMessaging;

namespace Mcd.Interop.Windowing;

/// <summary>The windows a person would call windows, and whose they are.</summary>
public static unsafe class ProgramWindows
{
    /// <summary>
    /// Every window a person could switch to, the front one first, with the
    /// process it belongs to.
    /// </summary>
    /// <remarks>
    /// A window on another virtual desktop is hidden the same way as a store
    /// program's that is not there at all, and is left out with it.
    /// </remarks>
    public static List<(nint Window, uint Process)> Open()
    {
        var found = new List<(nint, uint)>(32);
        GCHandle handle = GCHandle.Alloc(found);

        try
        {
            PInvoke.EnumWindows(&Each, new LPARAM(GCHandle.ToIntPtr(handle)));
        }
        finally
        {
            handle.Free();
        }

        return found;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static BOOL Each(HWND window, LPARAM data)
    {
        const nint ToolWindow = 0x00000080;
        const int ExStyle = -20;

        if (!PInvoke.IsWindowVisible(window)
            || !PInvoke.GetWindow(window, GET_WINDOW_CMD.GW_OWNER).IsNull
            || (PInvoke.GetWindowLongPtr(window, (WINDOW_LONG_PTR_INDEX)ExStyle) & ToolWindow) != 0
            || PInvoke.GetWindowTextLength(window) == 0)
        {
            return true;
        }

        uint cloaked = 0;
        PInvoke.DwmGetWindowAttribute(window, DWMWINDOWATTRIBUTE.DWMWA_CLOAKED, &cloaked, sizeof(uint));

        if (cloaked != 0)
        {
            return true;
        }

        // A store program's window is a frame that belongs to Windows; the
        // program's own part is inside it.
        HWND inside;

        fixed (char* core = "Windows.UI.Core.CoreWindow")
        {
            inside = PInvoke.FindWindowEx(window, HWND.Null, core, null);
        }

        uint process = 0;
        PInvoke.GetWindowThreadProcessId(inside.IsNull ? window : inside, &process);
        ((List<(nint, uint)>)GCHandle.FromIntPtr(data.Value).Target!).Add(((nint)window.Value, process));
        return true;
    }
}
