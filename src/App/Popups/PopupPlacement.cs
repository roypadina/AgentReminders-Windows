using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using PadinaDesign;

namespace AgentReminders.App;

/// <summary>Anchors the kit window at the top right of the pointer's work area. PDPopupPlace.Top
/// centers on the primary work area. The kit still owns showing, activation and z-order.</summary>
internal static class PopupPlacement
{
    private const uint NearestMonitor = 2;
    private const uint NoSize = 1, NoMove = 2, NoZOrder = 4, NoActivate = 0x10;
    private const int WindowPosChanging = 0x46, SettingChange = 0x1A, DisplayChange = 0x7E, DpiChange = 0x02E0;
    private const double Edge = 12;

    internal static Size InitialRoom() => Inside(PDScreen.Room(), 1);

    private static Size Inside(Rect pixels, double scale)
    {
        var margin = Margin(scale);
        return new(Math.Max(1, (pixels.Width - 2 * margin) / scale),
            Math.Max(1, (pixels.Height - 2 * margin) / scale - 2));
    }

    internal static void Attach(FrameworkElement face, Action<Size> fit, Func<(Rect Work, double Scale)>? workArea = null)
    {
        if (Window.GetWindow(face) is not { } window ||
            PresentationSource.FromVisual(face) is not HwndSource source || PDScreen.MadeUp is not null && workArea is null) return;
        var handle = source.Handle;
        var monitor = GetCursorPos(out var pointer) ? MonitorFromPoint(pointer, NearestMonitor) : 0;
        DispatcherOperation? refit = null;

        // WPF proposes its current DPI's size. The native move uses physical pixels and
        // keeps its monitor until that monitor disappears, even when the mouse leaves.
        source.AddHook(Place);
        window.DpiChanged += OnDpiChanged;
        window.Closed += (_, _) =>
        {
            refit?.Abort();
            window.DpiChanged -= OnDpiChanged;
            if (!source.IsDisposed) source.RemoveHook(Place);
        };
        FitAndPlace();

        void QueueFit() => refit ??= window.Dispatcher.InvokeAsync(FitAndPlace, DispatcherPriority.Loaded);
        void OnDpiChanged(object sender, DpiChangedEventArgs e) => QueueFit();

        (Rect Work, double Scale) CurrentArea()
        {
            if (workArea is not null) return workArea();
            if (!WorkArea(monitor, out var bounds, out var scale))
            {
                monitor = MonitorFromWindow(handle, NearestMonitor);
                if (!WorkArea(monitor, out bounds, out scale)) return (Rect.Empty, 1);
            }
            return (bounds.Bounds, scale);
        }

        void FitAndPlace()
        {
            refit = null;
            var (work, scale) = CurrentArea();
            if (work.IsEmpty) return;
            var available = Inside(work, scale);
            var primary = InitialRoom(); // The kit still measures Own pop-ups against this work area.
            fit(new Size(Math.Min(primary.Width, available.Width), Math.Min(primary.Height, available.Height)));
            window.SizeToContent = SizeToContent.WidthAndHeight;
            window.UpdateLayout();
            SetWindowPos(handle, 0, 0, 0, 0, 0, NoSize | NoZOrder | NoActivate);
        }

        nint Place(nint hwnd, int message, nint wparam, nint lparam, ref bool handled)
        {
            if (message is SettingChange or DisplayChange or DpiChange)
            {
                QueueFit();
                return 0;
            }
            if (message != WindowPosChanging) return 0;
            var move = Marshal.PtrToStructure<WindowPosition>(lparam);
            if ((move.Flags & (NoMove | NoSize)) == (NoMove | NoSize)) return 0;
            var (work, scale) = CurrentArea();
            if (work.IsEmpty) return 0;
            var size = new Size(Math.Max(0, move.Width), Math.Max(0, move.Height));
            if ((move.Flags & NoSize) != 0 && GetWindowRect(hwnd, out var windowBounds))
                size = windowBounds.Bounds.Size;
            var at = TopRight(work, size, scale);
            (move.X, move.Y) = ((int)at.X, (int)at.Y);
            if ((move.Flags & NoSize) == 0) (move.Width, move.Height) = ((int)at.Width, (int)at.Height);
            move.Flags &= ~NoMove;
            Marshal.StructureToPtr(move, lparam, fDeleteOld: false);
            return 0;
        }
    }

    private static int Margin(double scale) => (int)Math.Round(Edge * scale);

    internal static Rect TopRight(Rect work, Size size, double scale)
    {
        var edgeX = Math.Min(Margin(scale), Math.Max(0, (int)(work.Width - 1) / 2));
        var edgeY = Math.Min(Margin(scale), Math.Max(0, (int)(work.Height - 1) / 2));
        var width = Math.Min(size.Width, work.Width - 2 * edgeX);
        var height = Math.Min(size.Height, work.Height - 2 * edgeY);
        return new Rect(work.Right - width - edgeX, work.Top + edgeY, width, height);
    }

    internal static Func<bool>? TrackPointer(Window window)
    {
        if (!GetWindowRect(new WindowInteropHelper(window).Handle, out var bounds)) return null;
        return () => GetCursorPos(out var at) && at.X >= bounds.Left && at.X < bounds.Right && at.Y >= bounds.Top && at.Y < bounds.Bottom;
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
    [StructLayout(LayoutKind.Sequential)] private struct Edges
    {
        public int Left, Top, Right, Bottom;
        internal readonly Rect Bounds => new(Left, Top, Right - Left, Bottom - Top);
    }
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
