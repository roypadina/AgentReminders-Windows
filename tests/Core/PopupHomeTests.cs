using System.Drawing;
using AgentReminders.App;

namespace AgentReminders.Tests;

public sealed class PopupHomeTests
{
    [Theory]
    [InlineData(-1920, 60, 1920, 920, 1.5, -648, 78)] // Taskbar above
    [InlineData(-1872, 0, 1872, 980, 1.5, -648, 18)]  // Taskbar at left
    [InlineData(0, -980, 1872, 980, 1.5, 1224, -962)] // Taskbar at right
    [InlineData(0, 0, 1920, 940, 1, 1488, 12)]        // Taskbar below
    public void HomeUsesThePhysicalWorkArea(int left, int top, int width, int height, double scale, int x, int y)
    {
        var work = new Rectangle(left, top, width, height);
        var size = new Size((int)(420 * scale), (int)(200 * scale));
        var home = PopupHome.TopRight(work, size, scale, fit: true);
        Assert.Equal(new Rectangle(new Point(x, y), size), home);
        Assert.True(work.Contains(home));
    }

    [Fact]
    public void HomeFitsASmallWorkAreaAt150Percent()
    {
        var work = new Rectangle(2050, 0, 150, 130);
        var size = new Size(630, 300);
        Assert.Equal(new Rectangle(2068, 18, 114, 94), PopupHome.TopRight(work, size, 1.5, fit: true));
        Assert.Equal(size, PopupHome.TopRight(work, size, 1.5, fit: false).Size);
    }
}
