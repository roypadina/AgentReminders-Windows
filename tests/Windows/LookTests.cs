using AgentReminders.App;
using PadinaDesign;

namespace AgentReminders.Tests;

public sealed class LookTests
{
    /// <summary>A new symbol in AppModel gets its icon here, or it shows the (i).</summary>
    [Fact]
    public void EveryRemindersSymbolHasAnIcon()
    {
        foreach (var action in Enum.GetValues<ReminderAction>())
            Assert.NotEqual(PDGlyph.Info, AppLook.Glyph(Look.Symbol(ReminderTestSupport.Sample(action: action))));
    }
}
