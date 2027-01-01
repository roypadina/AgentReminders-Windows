using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using PadinaDesign;

namespace AgentReminders.App;

/// <summary>Anchors the kit window at the top right of the pointer's work area. PDPopupPlace.Top
/// centers on the primary work area. The kit still owns showing, activation and z-order.</summary>
internal static class PopupPlacement
{
    private const uint NearestMonitor = 2;
    private const uint NoSize = 1, NoMove = 2, NoZOrder = 4, NoActivate = 0x10;
    private const int WindowPosChanging = 0x46;
    private const double Edge = 12;

    internal static Size InitialRoom() => Inside(PDScreen.Room());

    private static Size Inside(Rect room) =>
        new(Math.Max(1, room.Width - 2 * Edge), Math.Max(1, room.Height - 2 * Edge - 2));

    internal static void Attach(FrameworkElement face, Action<Size> fit)
    {
        if (Window.GetWindow(face) is not { } window ||
            PresentationSource.FromVisual(face) is not HwndSource source) return;
        if (PDScreen.MadeUp is not null) return;
        var handle = source.Handle;
        var monitor = GetCursorPos(out var pointer) ? MonitorFromPoint(pointer, NearestMonitor) : 0;

        // WPF proposes the size in the window's current DPI. Anchor in physical pixels so
        // a secondary monitor to the left (or one with a different DPI) has the right origin.
        source.AddHook(Place);
        window.Closed += (_, _) => { if (!source.IsDisposed) source.RemoveHook(Place); };
        var room = PDScreen.Room();
        if (WorkArea(monitor, out var bounds, out var scale))
            room = new Rect(0, 0, Math.Min(room.Width, (bounds.Right - bounds.Left) / scale),
                Math.Min(room.Height, (bounds.Bottom - bounds.Top) / scale));
        fit(Inside(room));
        window.SizeToContent = SizeToContent.WidthAndHeight;
        SetWindowPos(handle, 0, 0, 0, 0, 0, NoSize | NoZOrder | NoActivate);

        nint Place(nint hwnd, int message, nint wparam, nint lparam, ref bool handled)
        {
            if (message != WindowPosChanging) return 0;
            var move = Marshal.PtrToStructure<WindowPosition>(lparam);
            if ((move.Flags & (NoMove | NoSize)) == (NoMove | NoSize)) return 0;
            if (!WorkArea(monitor, out var work, out var dpiScale))
            {
                monitor = MonitorFromWindow(hwnd, NearestMonitor);
                if (!WorkArea(monitor, out work, out dpiScale)) return 0;
            }
            var width = move.Width;
            if ((move.Flags & NoSize) != 0 && GetWindowRect(hwnd, out var windowBounds))
                width = windowBounds.Right - windowBounds.Left;
            (move.X, move.Y) = TopRight(work.Left, work.Top, work.Right, width, dpiScale);
            move.Flags &= ~NoMove;
            Marshal.StructureToPtr(move, lparam, fDeleteOld: false);
            return 0;
        }
    }

    internal static (int X, int Y) TopRight(int left, int top, int right, int width, double scale)
    {
        var edge = (int)Math.Round(Edge * scale);
        return (Math.Max(left, right - width - edge), top + edge);
    }

    private static bool WorkArea(nint monitor, out Edges work, out double scale)
    {
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        work = default;
        scale = 1;
        if (monitor == 0 || !GetMonitorInfoW(monitor, ref info)) return false;
        work = info.Work;
        if (GetDpiForMonitor(monitor, 0, out var dpi, out _) == 0 && dpi != 0) scale = dpi / 96.0;
        return true;
    }

    [StructLayout(LayoutKind.Sequential)] private struct PointPixels { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct Edges { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct MonitorInfo { public int Size; public Edges Full, Work; public uint Flags; }
    [StructLayout(LayoutKind.Sequential)] private struct WindowPosition { public nint Window, After; public int X, Y, Width, Height; public uint Flags; }

    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetCursorPos(out PointPixels point);
    [DllImport("user32.dll")] private static extern nint MonitorFromPoint(PointPixels point, uint flags);
    [DllImport("user32.dll")] private static extern nint MonitorFromWindow(nint window, uint flags);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetMonitorInfoW(nint monitor, ref MonitorInfo info);
    [DllImport("shcore.dll")] private static extern int GetDpiForMonitor(nint monitor, int kind, out uint x, out uint y);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetWindowRect(nint window, out Edges rect);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);
}
