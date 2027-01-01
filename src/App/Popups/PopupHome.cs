using System.Drawing;

namespace AgentReminders.App;

internal static class PopupHome
{
    internal static int Margin(double scale) => (int)Math.Round(12 * scale);

    internal static Rectangle TopRight(Rectangle work, Size size, double scale, bool fit)
    {
        var edgeX = Math.Min(Margin(scale), Math.Max(0, (work.Width - 1) / 2));
        var edgeY = Math.Min(Margin(scale), Math.Max(0, (work.Height - 1) / 2));
        var width = fit ? Math.Min(size.Width, work.Width - 2 * edgeX) : size.Width;
        var height = fit ? Math.Min(size.Height, work.Height - 2 * edgeY) : size.Height;
        return new Rectangle(work.Right - width - edgeX, work.Top + edgeY, width, height);
    }
}
