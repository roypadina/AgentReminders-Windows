using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Shapes;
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
    private ValueList<Reminder> snapshots = [];
    private bool filling;

    internal StatusPanel(Store store, Action<MenuEntry> invoke, Func<IEnumerable<PDMenuEntry?>> menu, string? expanded = null)
    {
        (this.store, this.invoke, this.menu) = (store, invoke, menu);
        if (expanded is not null) model.Toggle(expanded);
        SetDock(footer, Dock.Bottom);
        Children.Add(footer);
        Children.Add(list = new PDPanelList(rows.Margin(12, 10, 12, 9)));
        Refresh();
        Loaded += (_, _) => { store.Changed += Refresh; Refresh(); };
        Unloaded += (_, _) => store.Changed -= Refresh;
        PreviewKeyDown += (_, e) =>
        {
            if (Keyboard.Modifiers != ModifierKeys.Control || e.IsRepeat) return;
            var (kind, enabled) = e.Key switch
            {
                Key.Z => (ActionKind.Undo, store.UndoLine is not null),
                Key.H => (ActionKind.History, true),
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
        var shown = current.Due.Select(r => store.Reminder(r.Row.ID)).Concat(current.Upcoming.Select(r => store.Reminder(r.ID)))
            .OfType<Reminder>().ToValueList();
        if (previous == current && shown == snapshots) return;
        var before = previous;
        previous = current;

        if (before is null || before.Header != current.Header || before.FileProblem != current.FileProblem)
            list.Header = BuildHeader(current.Header);

        if (before is null || before.FileProblem != current.FileProblem)
            list.Bar = current.FileProblem is { } warning ? new PDBanner(warning).Margin(12, 7, 12, 7) : null;

        if (before is null || before.Due != current.Due || before.Upcoming != current.Upcoming ||
            before.UpcomingCount != current.UpcomingCount || before.Empty != current.Empty || shown != snapshots)
        {
            snapshots = shown;
            var byId = shown.ToDictionary(r => r.Id, StringComparer.Ordinal);
            var focus = LiveFocus.Capture(rows);
            filling = true;
            dueControls.Clear();
            var body = new List<UIElement?>();
            if (current.Empty is { } empty)
                body.Add(new PDEmpty(empty.Title, empty.Text ?? "", PDGlyph.Bell, PDRole.News,
                    empty.Buttons?.FirstOrDefault() is { } add ? NewButton(add.Label, add.Enabled) : null));
            body.AddRange(current.Due.Select(row => BuildDue(row, byId[row.Row.ID])));
            if (current.Upcoming.Count > 0)
            {
                body.Add(new PDHeading($"Upcoming {current.UpcomingCount}"));
                body.AddRange(current.Upcoming.Select(row => BuildUpcoming(row, byId[row.ID])));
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
                : new PDButton("Open Agent Reminders", () => invoke(new("Open Agent Reminders", ActionKind.OpenMain)), "Open the reminders window", small: true)
                    { HorizontalAlignment = HorizontalAlignment.Left };
            AutomationProperties.SetLiveSetting(end, AutomationLiveSetting.Polite);
            footer.Child = V(0, Hairline(), end.Margin(12, 7, 12, 9));
        }
    }

    private PDHeader BuildHeader(PanelHeader content)
    {
        var header = new PDHeader(content.Sentence,
            content.Chips.Select(c => new PDCount(Role(c.Tone), c.Count, c.Label)).ToArray(),
            status: content.Paused ?? "", more: menu).Named("Agent Reminders. " + content.Sentence);

        // The kit puts More over both the full and collapsed header. Use the same slot and reserve room in both faces.
        if (header.Child is Grid face && face.Children.OfType<PDButton>().SingleOrDefault() is { } more)
        {
            var add = PDButton.OnlyIcon(PDGlyph.Add, "New Reminder", () => invoke(new("New Reminder", ActionKind.New)), PDButtonKind.OnHero)
                .Named("New Reminder", "Ctrl+N").Tip("New Reminder (Ctrl+N)");
            add.IsEnabled = !store.ChangesOff;
            add.Opacity = add.IsEnabled ? 1 : 0.5;
            add.Content = new Grid
            {
                Children =
                {
                    new Ellipse { Width = 14, Height = 14, StrokeThickness = 1.2 }.Color(Shape.StrokeProperty, PDColor.Accent),
                    Icon(PDGlyph.Add, 8, PDColor.Accent),
                },
            };
            (add.HorizontalAlignment, add.VerticalAlignment) = (more.HorizontalAlignment, more.VerticalAlignment);
            add.Margin = new Thickness(0, more.Margin.Top, more.Margin.Right + more.Width, 0);
            foreach (var section in face.Children.OfType<FrameworkElement>().Where(child => child != more))
            {
                var margin = section.Margin;
                section.Margin = new Thickness(margin.Left, margin.Top, margin.Right + add.Width, margin.Bottom);
            }
            face.Children.Insert(face.Children.IndexOf(more), add);
        }
        return header;
    }

    private PDButton NewButton(string label, bool enabled) =>
        new(label, () => invoke(new(label, ActionKind.New)), "New Reminder (Ctrl+N)", small: true, glyph: PDGlyph.Add) { IsEnabled = enabled };

    private PDRow BuildDue(PanelRow content, Reminder shown)
    {
        var row = content.Row;
        var primary = Button(content.Action, shown);
        var done = content.Done is { } secondary ? Button(secondary, shown) : null;
        var details = new ActionButton("Show Details", ActionKind.Details, Tip: "Show it in the window", Symbol: "macwindow");
        void ShowDetails() => _ = store.Panels.InvokeTray(shown, new(details.Label, details.Kind));

        var pills = new PDFlow(6, [.. DuePills(content)]);
        FrameworkElement steps;
        if (content.Step is { } step)
        {
            var words = Runs(PDFont.Body, ("First: ", PDColor.SecondaryInk, false), (step, PDColor.Ink, true));
            words.TextWrapping = TextWrapping.Wrap;
            var box = Box(V(6, words, new PDFlow(6, primary, Button(details, shown), done)), PDColor.Soft, PDRadius.Quote, 10, 8);
            steps = V(6, pills, box);
        }
        else
        {
            steps = new RowActions(pills, new PDFlow(5, primary, done));
        }

        var show = PDButton.OnlyIcon(AppLook.Glyph("macwindow"), details.Label, ShowDetails, size: 13)
            .Color(Control.ForegroundProperty, PDColor.Accent).Tip(details.Tip!);
        show.Width = 22;
        show.Height = 18;
        show.Focusable = false; // Enter invokes the row and the menu also exposes Show Details.
        show.Visibility = Visibility.Hidden;
        var (title, age) = Title(row, show);
        var card = new PDRow(Sign(row.Tone, row.Symbol), "", line: V(1, title, V(4, Line(row), steps).Margin(0, 1)))
        {
            Launch = ShowDetails,
            Key = row.ID,
            Menu = () => content.Menu.Select(entry => StatusItem.Render(entry, choice => _ = store.Panels.InvokeTray(shown, choice))),
            Details = () => new PDDetails(facts: content.Facts.Select(fact => new PDFact(fact.Label, fact.Value)),
                buttons: content.Details.Select(button => Button(button, shown))),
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
        }.Named(SpokenName(row), "Show Details (Enter)");
        card.MouseEnter += (_, _) => (show.Visibility, age.Visibility) = (Visibility.Visible, Visibility.Hidden);
        card.MouseLeave += (_, _) => (show.Visibility, age.Visibility) = (Visibility.Hidden, Visibility.Visible);
        return dueControls[row.ID] = card;
    }

    private PDRow BuildUpcoming(ReminderRow row, Reminder shown) => new PDRow(Sign(row.Tone, row.Symbol), "",
        line: V(1, Title(row).Title, Line(row)))
    {
        Key = row.ID,
        Toggle = () => _ = store.Panels.InvokeTray(shown, new("Show Details", ActionKind.Details)),
        Launch = () => _ = store.Panels.InvokeTray(shown, new("Show Details", ActionKind.Details)),
    }.Named(SpokenName(row));

    private static (FrameworkElement Title, TextBlock Age) Title(ReminderRow row, PDButton? show = null)
    {
        var name = Said(row.Title, row.Strong ? PDFont.Title : PDFont.TitleCalm, lines: 2);
        var age = Text(row.Age, PDFont.Meta, PDColor.SecondaryInk).Margin(0, 2);
        if (show is null && row.Age.Length == 0) return (name, age);
        age.HorizontalAlignment = HorizontalAlignment.Right;
        var trailing = new Grid { VerticalAlignment = VerticalAlignment.Top, Children = { age } };
        if (show is not null)
        {
            show.HorizontalAlignment = HorizontalAlignment.Right;
            show.VerticalAlignment = VerticalAlignment.Top;
            trailing.Children.Add(show);
        }
        return (Fill(name, right: trailing.Margin(8)), age);
    }

    /// <summary>Keep the actions at the right edge, moving them together below the status when they need another line.</summary>
    private sealed class RowActions : Panel
    {
        private const double Gap = 5;
        private readonly FrameworkElement status, actions;

        internal RowActions(FrameworkElement status, FrameworkElement actions)
        {
            (this.status, this.actions) = (status, actions);
            Children.Add(status);
            Children.Add(actions);
        }

        private bool Fits(double width) => status.DesiredSize.Width + Gap + actions.DesiredSize.Width <= width;

        protected override Size MeasureOverride(Size room)
        {
            status.Measure(room);
            actions.Measure(room);
            var (left, right) = (status.DesiredSize, actions.DesiredSize);
            return Fits(room.Width)
                ? new(left.Width + Gap + right.Width, Math.Max(left.Height, right.Height))
                : new(Math.Max(left.Width, right.Width), left.Height + Gap + right.Height);
        }

        protected override Size ArrangeOverride(Size room)
        {
            var (left, right) = (status.DesiredSize, actions.DesiredSize);
            var leftWidth = Math.Min(left.Width, room.Width);
            var rightWidth = Math.Min(right.Width, room.Width);
            var together = Fits(room.Width);
            var height = Math.Max(left.Height, right.Height);
            status.Arrange(new Rect(0, together ? (height - left.Height) / 2 : 0, leftWidth, left.Height));
            actions.Arrange(new Rect(room.Width - rightWidth,
                together ? (height - right.Height) / 2 : left.Height + Gap, rightWidth, right.Height));
            return room;
        }
    }

    private static string SpokenName(ReminderRow row) =>
        string.Join(", ", new[] { row.Title, row.Kind, row.Age }.Concat(row.Pills.Select(pill => pill.Label))
            .Where(text => text.Length > 0));

    private static FrameworkElement? Line(ReminderRow row) => Look.Line(row.Place, row.Owner) is { Length: > 0 } line
        ? Said(line, PDFont.Meta, PDColor.SecondaryInk, lines: 1).Tip(line) : null;

    private static IEnumerable<UIElement> DuePills(PanelRow content) => content.Row.Pills.Select(pill =>
        new PDPill(pill.Label, AppLook.Glyph(content.StatusSymbol), Role(pill.Tone), filled: true).Tip(pill.Label));

    private PDButton Button(ActionButton button, Reminder shown)
    {
        var entry = new MenuEntry(button.Label, button.Kind, button.Enabled,
            Option: button.Kind == ActionKind.Snooze ? store.DefaultSnooze : null);
        return new(button.Label, () => _ = store.Panels.InvokeTray(shown, entry),
            button.Tip ?? button.Label, button.Prominent ? PDButtonKind.Filled
                : button.Kind == ActionKind.Run ? PDButtonKind.Tinted : PDButtonKind.Quiet,
            small: true, glyph: button.Symbol is { } glyph ? AppLook.Glyph(glyph) : null)
        {
            IsEnabled = button.Enabled && !button.Busy,
            Padding = new Thickness(8, 0, 8, 1),
        };
    }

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
