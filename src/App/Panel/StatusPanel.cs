using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using PadinaDesign;
using static PadinaDesign.PD;

namespace AgentReminders.App;

internal sealed class StatusPanel : DockPanel
{
    internal const double PanelWidth = 420, PanelHeight = 690;
    private readonly Store store;
    private readonly Action<MenuEntry> invoke;
    private readonly Func<IEnumerable<PDMenuEntry?>> menu;
    private readonly StatusPanelView model = new();
    private readonly PDRows rows = new();
    private readonly PDPanelList list;
    private readonly Border footer = new();
    private readonly Dictionary<string, PDRow> dueControls = new(StringComparer.Ordinal);
    private PanelContent? previous;
    private bool filling;

    internal StatusPanel(Store store, Action<MenuEntry> invoke, Func<IEnumerable<PDMenuEntry?>> menu, string? expanded = null)
    {
        (this.store, this.invoke, this.menu) = (store, invoke, menu);
        if (expanded is not null) model.Toggle(expanded);
        SetDock(footer, Dock.Bottom);
        Children.Add(footer);
        Children.Add(list = new PDPanelList(rows.Margin(12, 0, 12, 9)));
        Refresh();
        Loaded += (_, _) => { store.Changed += Refresh; Refresh(); };
        Unloaded += (_, _) => store.Changed -= Refresh;
        PreviewKeyDown += (_, e) =>
        {
            if (Keyboard.Modifiers != ModifierKeys.Control || e.IsRepeat) return;
            var (kind, enabled) = e.Key switch
            {
                Key.Z => (ActionKind.Undo, store.UndoLine is not null),
                Key.N => (ActionKind.New, !store.ChangesOff),
                Key.OemComma => (ActionKind.Settings, true),
                Key.Q => (ActionKind.Exit, true),
                _ => (ActionKind.None, false),
            };
            if (enabled) { invoke(new("", kind)); e.Handled = true; }
        };
    }

    internal void FocusList() => rows.Focus();

    private void Refresh()
    {
        var current = model.Content(store);
        if (previous == current) return;
        var before = previous;
        previous = current;

        if (before?.Header != current.Header)
            list.Header = new PDHeader(current.Header.Sentence,
                current.Header.Chips.Select(c => new PDCount(Role(c.Tone), c.Count, c.Label)).ToArray(),
                status: current.Header.Paused ?? "", more: menu).Named("Agent Reminders. " + current.Header.Sentence);

        if (before is null || before.FileProblem != current.FileProblem || (before.Empty is null) != (current.Empty is null))
            list.Bar = current.Empty is null || current.FileProblem is not null ? V(5,
                current.FileProblem is { } warning ? new PDBanner(warning) : null,
                current.Empty is null ? NewButton("New Reminder", !store.ChangesOff) : null).Margin(12, 7, 12, 7) : null;

        if (before is null || before.Due != current.Due || before.Upcoming != current.Upcoming ||
            before.UpcomingCount != current.UpcomingCount || before.Empty != current.Empty)
        {
            var focus = LiveFocus.Capture(rows);
            filling = true;
            dueControls.Clear();
            var body = new List<UIElement?>();
            if (current.Empty is { } empty)
                body.Add(new PDEmpty(empty.Title, empty.Text ?? "", PDGlyph.Bell, PDRole.News,
                    empty.Buttons?.FirstOrDefault() is { } add ? NewButton(add.Label, add.Enabled) : null));
            body.AddRange(current.Due.Select(BuildDue));
            if (current.Upcoming.Count > 0)
            {
                body.Add(new PDHeading($"Upcoming {current.UpcomingCount}"));
                body.AddRange(current.Upcoming.Select(BuildUpcoming));
            }
            if (current.MoreUpcoming > 0)
                body.Add(Text($"{current.MoreUpcoming} more upcoming", PDFont.Meta, PDColor.SecondaryInk));
            rows.Set(body);
            foreach (var row in current.Due) dueControls[row.Row.ID].IsOpen = row.Expanded;
            filling = false;
            focus?.Restore(rows);
        }

        if (before is null || before.UndoLine != current.UndoLine || before.CopyConfirmation != current.CopyConfirmation)
        {
            FrameworkElement end = current.UndoLine is { } undo ? new PDUndo(undo, "Undo", () => invoke(new("Undo", ActionKind.Undo)))
                : current.CopyConfirmation is { } copy ? Text(copy, PDFont.Meta, PDColor.SecondaryInk, wrap: true)
                : new PDButton("Open Agent Reminders", () => invoke(new("Open Agent Reminders", ActionKind.OpenMain)), "Open the reminders window", small: true);
            AutomationProperties.SetLiveSetting(end, AutomationLiveSetting.Polite);
            footer.Child = V(0, Hairline(), end.Margin(12, 7, 12, 9));
        }
    }

    private PDButton NewButton(string label, bool enabled) =>
        new(label, () => invoke(new(label, ActionKind.New)), "New Reminder (Ctrl+N)", small: true, glyph: PDGlyph.Add) { IsEnabled = enabled };

    private PDRow BuildDue(PanelRow content)
    {
        var row = content.Row;
        var primary = Button(content.Action, row.ID);
        var done = content.Done is { } secondary ? Button(secondary, row.ID) : null;
        var details = new ActionButton("Show Details", ActionKind.Details, Tip: "Show it in the window", Symbol: "macwindow");
        FrameworkElement steps;
        if (content.Step is { } step)
        {
            var words = Runs(PDFont.Body, ("First: ", PDColor.SecondaryInk, false), (step, PDColor.Ink, true));
            words.TextWrapping = TextWrapping.Wrap;
            var box = Box(V(6, words, new PDFlow(6, primary, Button(details, row.ID), done)), PDColor.Soft, PDRadius.Quote, 10, 8);
            steps = V(6, new PDFlow(6, [.. DuePills(content)]), box);
        }
        else
        {
            var show = PDButton.OnlyIcon(AppLook.Glyph("macwindow"), details.Label, () =>
                invoke(new(details.Label, details.Kind, ReminderID: row.ID)), size: 13)
                .Named(details.Label, details.Tip!).Tip(details.Tip!);
            show.Width = 22;
            show.Height = 26;
            show.VerticalAlignment = VerticalAlignment.Bottom;
            steps = Fill(new PDFlow(5, [.. DuePills(content), primary, done]), right: show);
        }
        return dueControls[row.ID] = new PDRow(Sign(row.Tone, row.Symbol), row.Title, row.Strong, when: row.Age,
            line: V(4, Line(row), steps).Margin(0, 1), titleLines: 2)
        {
            Key = row.ID,
            Menu = () => content.Menu.Select(entry => StatusItem.Render(entry, invoke)),
            Details = () => new PDDetails(facts: content.Facts.Select(fact => new PDFact(fact.Label, fact.Value)),
                buttons: content.Details.Select(button => Button(button, row.ID))),
            Opened = open =>
            {
                if (filling) return;
                if (open)
                {
                    if (model.ExpandedID is { } old && old != row.ID && dueControls.TryGetValue(old, out var former)) former.IsOpen = false;
                    if (model.ExpandedID != row.ID) model.Toggle(row.ID);
                }
                else if (model.ExpandedID == row.ID) model.Hide();
            },
        }.Named(SpokenName(row));
    }

    private PDRow BuildUpcoming(ReminderRow row) => new PDRow(Sign(row.Tone, row.Symbol), row.Title, false, when: row.Age,
        line: Line(row), titleLines: 2)
    {
        Key = row.ID,
        Toggle = () => invoke(new("Show Details", ActionKind.Details, ReminderID: row.ID)),
        Launch = () => invoke(new("Show Details", ActionKind.Details, ReminderID: row.ID)),
    }.Named(SpokenName(row));

    private static string SpokenName(ReminderRow row) =>
        string.Join(", ", new[] { row.Title, row.Kind, row.Age }.Concat(row.Pills.Select(pill => pill.Label))
            .Where(text => text.Length > 0));

    private static FrameworkElement? Line(ReminderRow row) => Look.Line(row.Place, row.Owner) is { Length: > 0 } line
        ? Said(line, PDFont.Meta, PDColor.SecondaryInk, lines: 1).Tip(line) : null;

    private static IEnumerable<UIElement> DuePills(PanelRow content) => content.Row.Pills.Select(pill =>
        new PDPill(pill.Label, AppLook.Glyph(content.StatusSymbol), Role(pill.Tone), filled: true).Tip(pill.Label));

    private PDButton Button(ActionButton button, string id) =>
        new(button.Label, () => invoke(new(button.Label, button.Kind, button.Enabled, ReminderID: id)),
            button.Tip ?? button.Label, button.Prominent ? PDButtonKind.Filled
                : button.Kind == ActionKind.Run ? PDButtonKind.Tinted : PDButtonKind.Quiet,
            small: true, glyph: button.Symbol is { } glyph ? AppLook.Glyph(glyph) : null)
        {
            IsEnabled = button.Enabled && !button.Busy,
            Padding = new Thickness(8, 0, 8, 1),
        };

    internal static PDSign Sign(Tone tone, string symbol) => new(Role(tone), new PDIcon(AppLook.Glyph(symbol)));
    internal static PDRole Role(Tone tone) => tone switch
    {
        Tone.Fix => PDRole.Fix,
        Tone.Turn => PDRole.Turn,
        Tone.Waiting => PDRole.Waiting,
        Tone.Done => PDRole.Done,
        Tone.News => PDRole.News,
        _ => PDRole.Quiet,
    };
}
