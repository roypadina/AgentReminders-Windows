using System.Windows;
using System.Windows.Controls;
using PadinaDesign;

namespace AgentReminders.App;

internal static class MarkToast
{
    internal const double Width = 320;

    internal static Border Make(AlertItem item, CardContent card, Action<AlertItem, ActionButton> press)
    {
        var header = PD.Fill(PopupStyles.Source(), right: PopupStyles.Close(item, card.Close, press));
        var surface = PopupStyles.Surface(PD.V(4, header, PopupStyles.State(card),
            PopupStyles.Title(card.Title, 2), PopupStyles.Line(card.Quote, 2)), PDRadius.Window);
        surface.Padding = new Thickness(12, 6, 8, 10);
        surface.Tag = item.ID;
        return surface;
    }
}
