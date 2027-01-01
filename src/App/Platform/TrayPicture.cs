using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using Icon = System.Drawing.Icon;

namespace AgentReminders.App;

/// <summary>A clock and due dot (or count), drawn for the taskbar's scale and color independently of the app's theme.</summary>
internal sealed class TrayPicture : IDisposable
{
    private readonly Dispatcher dispatcher = Dispatcher.CurrentDispatcher;
    private (bool Dot, bool Paused, string? Count, int Size, Color Ink) drawn;
    private bool disposed;

    internal TrayPicture(TrayLook look)
    {
        drawn = Key(look);
        Icon = Make(drawn.Dot, drawn.Paused, drawn.Count, drawn.Size, drawn.Ink);
        SystemEvents.UserPreferenceChanged += PreferenceChanged;
        SystemEvents.DisplaySettingsChanged += DisplayChanged;
    }

    internal Icon Icon { get; private set; }
    internal event Action? Changed;

    internal void Show(TrayLook look) => Show(Key(look));

    private void Show((bool Dot, bool Paused, string? Count, int Size, Color Ink) next)
    {
        if (disposed || next == drawn) return;
        using var old = Icon;
        Icon = Make(next.Dot, next.Paused, next.Count, next.Size, next.Ink);
        drawn = next;
        Changed?.Invoke();
    }

    private static (bool, bool, string?, int, Color) Key(TrayLook look) => (look.Dot, look.Paused, look.IconCount, Size(), Ink());

    private void PreferenceChanged(object sender, UserPreferenceChangedEventArgs e) => Again();
    private void DisplayChanged(object? sender, EventArgs e) => Again();
    private void Again() => dispatcher.BeginInvoke(() =>
    {
        if (!disposed) Show((drawn.Dot, drawn.Paused, drawn.Count, Size(), Ink()));
    });

    public void Dispose()
    {
        disposed = true;
        SystemEvents.UserPreferenceChanged -= PreferenceChanged;
        SystemEvents.DisplaySettingsChanged -= DisplayChanged;
        Icon.Dispose();
    }

    private static Color Ink()
    {
        if (SystemParameters.HighContrast) return SystemColors.WindowTextColor;
        var setting = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "SystemUsesLightTheme", null);
        return InkOn(setting is int value ? value != 0 : Environment.OSVersion.Version.Build >= 22000);
    }

    internal static Color InkOn(bool light) => light ? Color.FromRgb(26, 26, 26) : Colors.White;

    private static int Size()
    {
        var taskbar = FindWindow("Shell_TrayWnd", null);
        var dpi = taskbar == 0 ? 96 : (int)GetDpiForWindow(taskbar);
        return Math.Clamp((16 * dpi + 48) / 96, 16, 128);
    }

    private static Icon Make(bool dot, bool paused, string? count, int size, Color ink)
    {
        using var png = new MemoryStream();
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(Picture(dot, paused, count, size, ink)));
        encoder.Save(png);
        // Wrap the PNG in an ICO without allocating an HICON that needs a separate DestroyIcon.
        using var ico = new MemoryStream();
        using var writer = new BinaryWriter(ico);
        foreach (var word in new ushort[] { 0, 1, 1 }) writer.Write(word);
        writer.Write((byte)size);
        writer.Write((byte)size);
        foreach (var word in new ushort[] { 0, 1, 32 }) writer.Write(word);
        writer.Write((int)png.Length);
        writer.Write(22);
        png.WriteTo(ico);
        ico.Position = 0;
        return new Icon(ico, size, size);
    }

    internal static BitmapSource Picture(bool dot, bool paused, string? count, int size, Color ink)
    {
        var brush = new SolidColorBrush(ink);
        var visual = new DrawingVisual();
        using (var draw = visual.RenderOpen())
        {
            draw.PushOpacity(paused ? 0.5 : 1);
            draw.PushTransform(new ScaleTransform(size / 16.0, size / 16.0));
            if (count is null)
            {
                var pen = new Pen(brush, 1.35) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
                var clock = dot ? Geometry.Parse("M 14,7 A 6,6 0 1 1 9,1.7") : new EllipseGeometry(new Point(8, 8), 6, 6);
                draw.DrawGeometry(null, pen, clock);
                draw.DrawGeometry(null, pen, Geometry.Parse("M 8,4.5 L 8,8 L 11,9.5"));
            }
            else
            {
                var face = new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal);
                var text = new FormattedText(count, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, face, 16, brush, 1).BuildGeometry(new Point());
                var b = text.Bounds;
                var scale = Math.Min(12 / b.Width, 10 / b.Height);
                draw.PushTransform(new MatrixTransform(scale, 0, 0, scale, 7.5 - (b.Left + b.Width / 2) * scale, 9.5 - (b.Top + b.Height / 2) * scale));
                draw.DrawGeometry(brush, null, text);
                draw.Pop();
            }
            if (dot) draw.DrawEllipse(brush, null, new Point(13, 3), 2.15, 2.15);
        }
        var image = new RenderTargetBitmap(size, size, 96, 96, PixelFormats.Pbgra32);
        image.Render(visual);
        image.Freeze();
        return image;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint FindWindow(string @class, string? title);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint window);
}
