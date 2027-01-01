using System.Windows;
using System.Windows.Controls;
using PadinaDesign;

namespace AgentReminders.App;

internal static class AgentGuideWindow
{
    internal static FrameworkElement Content(string? text = null)
    {
        var guide = new PDSelectable(text ?? AgentSetup.Guide, PDFont.Code)
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            TextWrapping = TextWrapping.Wrap,
            Padding = new Thickness(16),
        };
        return guide.Named("Agent Reminders Agent Guide");
    }
}
