using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using PadinaDesign;
using PixelRect = System.Drawing.Rectangle;
using PixelSize = System.Drawing.Size;

namespace AgentReminders.App;

/// <summary>Anchors the kit window at the top right of the pointer's work area. PDPopupPlace.Top
/// centers on the primary work area. The kit still owns showing, activation and z-order.</summary>
internal static class PopupPlacement
{
    private const uint NearestMonitor = 2;
    private const uint NoSize = 1, NoMove = 2, NoZOrder = 4, NoActivate = 0x10;
    private const int WindowPosChanging = 0x46, SettingChange = 0x1A, DisplayChange = 0x7E, DpiChange = 0x02E0;

    internal static Size InitialRoom(PDPopupSpot spot) =>
        Inside(spot.Room ?? PDScreen.Room(), 1);

    private static Size Inside(Rect pixels, double scale)
    {
        var margin = PopupHome.Margin(scale);
        return new(Math.Max(1, (pixels.Width - 2 * margin) / scale),
            Math.Max(1, (pixels.Height - 2 * margin) / scale - 2));
    }

    internal static Action Attach(AlertPanel face, PDPopupSpot spot, Func<(Rect Work, double Scale)>? workArea = null,
        Func<bool>? pointerOver = null)
    {
        if (Window.GetWindow(face) is not { } window ||
            PresentationSource.FromVisual(face) is not HwndSource source ||
            PDScreen.MadeUp is not null && workArea is null) return () => { };
        var handle = source.Handle;
        var monitor = GetCursorPos(out var pointer) ? MonitorFromPoint(pointer, NearestMonitor) : 0;
        DispatcherOperation? refit = null;

        source.AddHook(Place);
        window.AddHandler(Mouse.GotMouseCaptureEvent, (MouseEventHandler)RestoreHome, true);
        window.DpiChanged += OnDpiChanged;
        window.IsVisibleChanged += OnVisibilityChanged;
        window.Closed += (_, _) =>
        {
            refit?.Abort();
            window.RemoveHandler(Mouse.GotMouseCaptureEvent, (MouseEventHandler)RestoreHome);
            window.DpiChanged -= OnDpiChanged;
            window.IsVisibleChanged -= OnVisibilityChanged;
            if (!source.IsDisposed) source.RemoveHook(Place);
        };
        FitAndPlace();
        return QueueFit;

        void QueueFit() => refit ??= window.Dispatcher.InvokeAsync(FitAndPlace, DispatcherPriority.Loaded);
        void OnDpiChanged(object sender, DpiChangedEventArgs e) => QueueFit();
        void OnVisibilityChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            if (window.IsVisible) QueueFit();
        }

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

        (int Top, int Height, double Scale)? RoomBelow()
        {
            if (spot.IsDragging || !window.IsVisible || pointerOver?.Invoke() != true ||
                !GetWindowRect(handle, out var frame) ||
                !WorkArea(MonitorFromWindow(handle, NearestMonitor), out var work, out var scale) ||
                frame.Top < work.Top || frame.Top >= work.Bottom) return null;
            return (frame.Top, work.Bottom - frame.Top, scale);
        }

        void FitAndPlace()
        {
            refit = null;
            if (spot.IsDragging) return;
            var (work, scale) = CurrentArea();
            if (work.IsEmpty) return;
            if (spot.Room is { } moved)
            {
                var available = Inside(moved, 1);
                if (RoomBelow() is { } held)
                    available.Height = Math.Min(available.Height, Math.Max(1, Math.Floor(held.Height / held.Scale)));
                face.Fit(available);
            }
            else
            {
                var available = Inside(work, scale);
                var primary = InitialRoom(spot); // The kit still measures the unmoved column on the primary screen.
                face.Fit(new Size(Math.Min(primary.Width, available.Width), Math.Min(primary.Height, available.Height)));
            }
            window.SizeToContent = SizeToContent.WidthAndHeight;
            window.UpdateLayout();
            SetWindowPos(handle, 0, 0, 0, 0, 0, NoSize | NoZOrder | NoActivate);
        }

        PDPixels? Frame()
        {
            var (work, scale) = CurrentArea();
            var size = face.DesiredSize;
            if (work.IsEmpty || size.Width <= 0 || size.Height <= 0) return null;
            var area = new PixelRect((int)work.X, (int)work.Y, (int)work.Width, (int)work.Height);
            var pixels = new PixelSize((int)Math.Round(Math.Ceiling(size.Width) * scale),
                (int)Math.Round(Math.Ceiling(size.Height) * scale));
            // Restore at the moved screen's DPI using the measured size in units.
            var moved = spot.IsMoved;
            var home = PopupHome.TopRight(area, pixels, scale, fit: !moved);
            var normal = new PDPixels(home.X, home.Y, home.Width, home.Height);
            var placed = spot.Place(normal, scale);
            // After a taller layout was shifted up, Restore can move a shrinking card
            // down toward its saved anchor. Keep the visible top until the pointer leaves.
            if (moved && RoomBelow() is { } held)
                return placed with { Y = held.Top, Height = Math.Min(placed.Height, held.Height) };
            if (!moved || spot.IsDragging || placed != normal) return placed;
            // The saved work area can shrink before the DPI/work-area refit.
            home = PopupHome.TopRight(area, pixels, scale, fit: true);
            return new(home.X, home.Y, home.Width, home.Height);
        }

        void RestoreHome(object sender, MouseEventArgs e)
        {
            // The kit sets its column home before moving. When its move was a no-op,
            // capture still reasserts our home before the kit can test the drop.
            if (spot.IsDragging) Frame();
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
            // SetHome precedes the kit's move. Place records the app's home and returns
            // the frame under the pointer during a drag, or the saved frame after a drop.
            if (Frame() is not { } at) return 0;
            (move.X, move.Y, move.Width, move.Height) = (at.X, at.Y, at.Width, at.Height);
            move.Flags &= ~(NoMove | NoSize);
            Marshal.StructureToPtr(move, lparam, fDeleteOld: false);
            return 0;
        }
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
