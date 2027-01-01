using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Win32;
using PadinaDesign;
using PadinaKit;
using static PadinaDesign.PD;

namespace AgentReminders.App;

internal sealed class ReminderEditor : ContentControl
{
    private readonly Store store;
    private readonly EditorModel model;
    private readonly EditorRequest request;
    private readonly Action<EditorRequest?> close;
    private readonly PDStack form = V(12);
    private readonly Border actionDetails = new();
    private readonly Border lateDetails = new();
    private readonly Border facts = new();
    private readonly TextBlock refusal = Text("", PDFont.Meta, PDColor.RoleInk(PDRole.Fix), lines: 5);
    private readonly Grid footer = new();
    private readonly PDStack startActions = H(8);
    private readonly PDStack endActions = H(8);
    private readonly TextBox title;
    private readonly PDDateTime due;
    private readonly PDLine reload;
    private readonly PDButton reloadButton;
    private bool leavingTime, pendingTime;
    private string timeProblem = "";
    private readonly PDRadios<ReminderAction> radios;
    private readonly List<(Reminder.Field Field, FrameworkElement Element)> problems = [];
    private ValueList<ActionButton>? buttonState;
    private ValueList<PanelFact>? originFacts, infoFacts;
    private bool? shownReadOnly;
    private bool running;
    private string? error, shownError, output;

    internal string Heading => model.Heading;
    internal bool HasUnsavedChanges => model.Dirty || pendingTime || timeProblem.Length > 0;

    internal ReminderEditor(Store store, EditorRequest request, Action<EditorRequest?> close,
        IEnumerable<ClaudeSessions.RecentSession>? recent = null)
    {
        (this.store, this.request, this.close) = (store, request, close);
        model = new(store, request, recent);
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        VerticalContentAlignment = VerticalAlignment.Stretch;
        title = new TextBox { Text = model.Draft.Title, FlowDirection = Direction(model.Draft.Title) }.Named("Title");
        PDHint.SetText(title, "Check the deploy on staging");
        title.TextChanged += (_, _) =>
        {
            model.Touch(Reminder.Field.Title);
            title.FlowDirection = Direction(title.Text);
            Edit(r => r with { Title = title.Text });
        };
        WatchFocus(title, Reminder.Field.Title);
        var titleRow = new PDBlock(V(4, Fill(title, left: Text("Title", PDFont.BodyStrong).Margin(0, 0, 14)),
            ProblemLine(Reminder.Field.Title)));
        var notes = Area("Notes", model.Draft.Notes, (r, value) => r with { Notes = value }, Reminder.Field.Notes, false);
        // The picker leaves an existing past due time alone. EditorModel checks any changed time against the current clock.
        due = new PDDateTime("Due", model.Draft.DueAt, DateTimeOffset.MinValue, value => Edit(r => r with { DueAt = value }));
        // The kit restores its last value on focus loss. Keep the invalid draft's message
        // until the user edits the time again or explicitly chooses a quick time.
        var timeBox = LiveFocus.Descendants(due).OfType<TextBox>().Single();
        WatchFocus(due, Reminder.Field.When);
        timeBox.PreviewLostKeyboardFocus += (_, _) =>
        {
            var invalid = timeProblem.Length > 0 ? timeBox.Text : null;
            leavingTime = true;
            Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
            {
                leavingTime = false;
                if (invalid is not null && timeProblem.Length > 0 && timeBox.IsLoaded && timeBox.IsEnabled)
                    timeBox.Text = invalid;
            });
        };
        timeBox.TextChanged += (_, _) =>
        {
            model.Touch(Reminder.Field.When);
            pendingTime = timeBox.Text != TimeZoneInfo.ConvertTime(due.Value, TimeZoneInfo.Local).ToString("t", CultureInfo.CurrentCulture);
            if (!leavingTime || due.Problem.Length > 0) timeProblem = due.Problem;
            if (timeProblem.Length > 0) due.Problem = "";
            Refresh();
        };
        due.PreviewKeyDown += (_, e) =>
        {
            if (e.OriginalSource == timeBox && e.Key == Key.Enter && timeProblem.Length > 0) e.Handled = true;
        };
        var quick = new PDFlow(6, Remind.Quick.Select(option => Button(EditorModel.QuickTitle(option), () =>
        {
            timeProblem = "";
            model.Touch(Reminder.Field.When);
            model.Quick(option);
            due.Value = model.Draft.DueAt;
            Refresh();
        }, "Set the due time")).ToArray());
        radios = new PDRadios<ReminderAction>("Action", Enum.GetValues<ReminderAction>().Select(action =>
            new PDRadios<ReminderAction>.Option(action, EditorModel.ActionTitle(action))), model.Draft.Action, action =>
        {
            model.Update(r => r with { Action = action });
            BuildAction();
            BuildRules();
            Refresh();
        });
        reloadButton = Button("Reload", () =>
        {
            if (!model.CanReload || request.ReminderID is not { } id) return;
            if (HasUnsavedChanges && !PDWindow.Ask(Window.GetWindow(this), "Reload Reminder?",
                    "Reloading replaces the unsaved changes in this editor.", "Reload")) return;
            close(new(id));
        });
        reload = new PDLine(EditorModel.ReloadMessage, control: reloadButton);
        form.Children.Add(new PDGroup("Reminder", titleRow, notes));
        form.Children.Add(new PDGroup("When", due, new PDBlock(quick), ProblemLine(Reminder.Field.When)));
        form.Children.Add(new PDGroup("Action", new PDBlock(radios)));
        form.Children.Add(actionDetails);
        form.Children.Add(new PDGroup("", model.PhoneCaption, null,
            Toggle("Send to phone", "iphone", model.Push, on => Edit(r => r with { Push = on }))));
        form.Children.Add(lateDetails);
        if (model.ShownLateAction is { } late)
        {
            var isCommand = late.Action == ReminderAction.Command;
            var actual = new PDSelectable(isCommand ? late.Command : late.Prompt, PDFont.Code) { TextWrapping = TextWrapping.Wrap };
            form.Children.Add(new PDGroup("Run Now Uses the Late Rule",
                new PDBlock(V(4, Text(isCommand ? "Command" : "Prompt", PDFont.BodyStrong), actual))));
        }

        footer.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        footer.ColumnDefinitions.Add(new());
        footer.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        refusal.Margin = new Thickness(8, 0, 8, 0);
        refusal.Visibility = Visibility.Collapsed;
        AutomationProperties.SetLiveSetting(refusal, AutomationLiveSetting.Polite);
        Grid.SetColumn(refusal, 1);
        Grid.SetColumn(endActions, 2);
        footer.Children.Add(startActions);
        footer.Children.Add(refusal);
        footer.Children.Add(endActions);

        var header = model.Original is { } original ? AgentReminders.MainView.Row(store, original, showState: false) : null;
        var sign = header is null ? new PDSign(PDRole.News, PDGlyph.Add, 36)
            : new PDSign(MainView.Role(header.Tone), AppLook.Glyph(header.Symbol), 36);
        Content = new PDSetupSheet(model.Heading, "", V(12, reload, form, facts), [], footer, scrolls: true, sign: sign);
        Loaded += (_, _) =>
        {
            store.Changed += Refresh;
            model.FolderChecked += Refresh;
            Refresh();
            if (!model.ReadOnly) title.Focus();
        };
        Unloaded += (_, _) =>
        {
            store.Changed -= Refresh;
            model.FolderChecked -= Refresh;
        };
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key != System.Windows.Input.Key.Escape || System.Windows.Input.Keyboard.Modifiers != System.Windows.Input.ModifierKeys.None) return;
            // WPF gives a calendar or combo box the first Escape to dismiss its dropdown.
            if (LiveFocus.Descendants(this).Any(element => element is DatePicker { IsDropDownOpen: true } or ComboBox { IsDropDownOpen: true })) return;
            e.Handled = true;
            close(null);
        };
        BuildAction();
        BuildRules();
        Refresh();
    }

    private void Edit(Func<Reminder, Reminder> change)
    {
        model.Update(change);
        error = null;
        Refresh();
    }

    private void BuildAction()
    {
        ForgetProblems(actionDetails);
        var draft = model.Draft;
        var groups = V(12);
        var folder = draft.Action != ReminderAction.Remind && model.ShowFolder ? Folder() : null;
        if (model.ShowSession)
        {
            var agent = new PDPicker<AgentKind>("Agent", Enum.GetValues<AgentKind>().Select(value => (value, value == AgentKind.Claude ? "Claude Code" : value.Title())), draft.Agent, value =>
            {
                model.Update(r => r with { Agent = value });
                Rebuild(actionDetails, BuildAction);
            });
            PDField? session = null;
            UIElement? recents = null;
            if (draft.Action == ReminderAction.Resume)
            {
                session = Field("Session ID", draft.SessionID ?? "", (r, value) => r with { SessionID = value.Length == 0 ? null : value },
                    Reminder.Field.Session, 320, mono: true, hint: "0f3c2a1e-…");
                var sessionBox = session.Box;
                if (model.ShowRecents && folder is not null)
                {
                    var folderBox = folder.Box;
                    PDButton? recentButton = null;
                    recentButton = Button("Recent…", async () =>
                    {
                        var button = recentButton!;
                        var menu = model.Recents;
                        if (menu.Count == 0 && store.AppMode == Store.Mode.App && !store.Foreign)
                        {
                            button.IsEnabled = false;
                            try
                            {
                                var env = Paths.Environment;
                                menu = await Task.Run(() => ClaudeSessions.Recent(env));
                            }
                            finally { button.IsEnabled = true; }
                        }
                        if (!button.IsLoaded || !model.ShowRecents) return;
                        var options = menu.Select(item => new PDMenuEntry(model.RecentTitle(item), () =>
                        {
                            model.PickRecent(item);
                            sessionBox.Text = model.Draft.SessionID ?? "";
                            folderBox.Text = model.Draft.Cwd ?? "";
                            Refresh();
                        })).ToArray();
                        PDMenu.Below(button, options.Length == 0 ? [new("No recent sessions", Enabled: false)] : options);
                    }, "Choose a recent Claude Code session", menu: true);
                    recents = new PDLine("Recent sessions", control: recentButton);
                }
            }

            groups.Children.Add(new PDGroup("Session", agent, session, recents, folder));
            groups.Children.Add(new PDGroup("Prompt",
                "Write it for a session that remembers nothing about today. The agent stops and you close the window.", null,
                Area("Prompt", draft.Prompt, (r, value) => r with { Prompt = value }, Reminder.Field.Prompt, showLabel: false),
                new PDToggle("Close the session when done", draft.CloseWhenDone, value => Edit(r => r with { CloseWhenDone = value }))));
        }
        if (draft.Action == ReminderAction.Command)
            groups.Children.Add(new PDGroup("Command", EditorModel.CommandCaption, null,
                Area("Command", draft.Command, (r, value) => r with { Command = value }, Reminder.Field.Command, showLabel: false), folder));
        if (model.ShowAuto)
            groups.Children.Add(new PDGroup("", model.AutoCaption, null,
                Toggle("Run automatically", "bolt.fill", draft.Auto, value => EditField(Reminder.Field.Auto, r => r with { Auto = value })),
                ProblemLine(Reminder.Field.Auto)));
        actionDetails.Child = groups;
    }

    private PDField Folder()
    {
        PDField? field = null;
        field = Field("Folder", model.Draft.Cwd ?? "", (r, value) => r with { Cwd = value.Length == 0 ? null : value },
            Reminder.Field.Folder, 220, hint: @"C:\Projects\App", button: Button("Choose…", () =>
            {
                if (Window.GetWindow(this) is not { } owner) return;
                var dialog = new OpenFolderDialog { Title = "Choose Folder", Multiselect = false };
                if (model.Draft.Cwd is { Length: > 0 } raw)
                {
                    try { dialog.InitialDirectory = LaunchPlanner.Directory(raw, store.Home); }
                    catch (LaunchError) { }
                }
                if (FileWindow.Show(dialog, owner))
                    field!.Box.Text = Look.Abbreviate(dialog.FolderName, store.Home);
            }, "Pick the folder"));
        return field;
    }

    private void BuildRules()
    {
        ForgetProblems(lateDetails);
        var lines = model.Draft.LateRules.Select((rule, index) => (UIElement)Rule(rule, index)).ToList();
        var add = Button("Add Rule", () =>
        {
            model.Touch(Reminder.Field.Late);
            model.AddRule();
            Rebuild(lateDetails, BuildRules);
        }, "Add what happens when it is this late", PDGlyph.Add);
        add.IsEnabled = model.CanAddRule;
        lines.Add(new PDBlock(add));
        if (model.Draft.Action == ReminderAction.Remind && model.ShowFolder) lines.Add(Folder());
        lines.Add(ProblemLine(Reminder.Field.Late));
        lateDetails.Child = new PDGroup("If it runs late", EditorModel.LateCaption, null, lines.ToArray());
    }

    private FrameworkElement Rule(LateRule rule, int index)
    {
        var unit = EditorModel.Unit(rule.After);
        var body = V(4);
        var seconds = EditorModel.Seconds(unit);
        var after = new PDNumber("After", (int)(rule.After / seconds), 1, (int)(When.MaxDuration / seconds), "",
            value => ChangeRule(index, draft => draft with { After = (value ?? 1) * seconds })) { Width = 176 };
        var units = Choice("Unit", Enum.GetValues<LateUnit>().Select(value => (value, value.ToString())), unit, value =>
        {
            model.Touch(Reminder.Field.Late);
            model.ChangeRule(index, draft => draft with
            {
                After = Math.Clamp(Math.Round(draft.After / seconds, MidpointRounding.AwayFromZero) * EditorModel.Seconds(value),
                    When.MinDuration, When.MaxDuration),
            });
            Rebuild(lateDetails, BuildRules);
        });
        var then = Choice("Then", Enum.GetValues<LateRule.Kind>().Select(value => (value, EditorModel.RuleTitle(value))),
            rule.Then, value =>
            {
                model.Touch(Reminder.Field.Late);
                model.ChangeRule(index, draft => new LateRule(draft.After, value, draft.Text));
                Rebuild(lateDetails, BuildRules);
            });
        var remove = PDButton.OnlyIcon(PDGlyph.Remove, "Remove this rule", () =>
        {
            model.Touch(Reminder.Field.Late);
            model.RemoveRule(index);
            Rebuild(lateDetails, BuildRules);
        }).Named("Remove Rule", "Remove this rule");
        AutomationProperties.SetAutomationId(units, $"late-unit-{index}");
        AutomationProperties.SetAutomationId(then, $"late-then-{index}");
        AutomationProperties.SetAutomationId(remove, $"late-remove-{index}");
        var options = H(8, units, then, remove).Margin(0, 5, 16);
        options.VerticalAlignment = VerticalAlignment.Top;
        var row = new Grid();
        row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new());
        Grid.SetColumn(options, 1);
        row.Children.Add(after);
        row.Children.Add(options);
        body.Children.Add(row);
        if (rule.Then is LateRule.Kind.Prompt or LateRule.Kind.Command)
        {
            var name = rule.Then == LateRule.Kind.Prompt ? "Prompt instead" : "Command instead";
            var editor = new PDEditor(name, rule.Text, value =>
                ChangeRule(index, draft => new LateRule(draft.After, draft.Then, value)), 64);
            WatchFocus(editor, Reminder.Field.Late);
            body.Children.Add(new PDBlock(editor));
        }
        return body;
    }

    private static ComboBox Choice<T>(string name, IEnumerable<(T Value, string Words)> choices, T value, Action<T> choose)
    {
        var box = new ComboBox { VerticalAlignment = VerticalAlignment.Center }.Named(name);
        foreach (var (option, words) in choices)
        {
            box.Items.Add(new ComboBoxItem { Content = words, Tag = option });
            if (EqualityComparer<T>.Default.Equals(value, option)) box.SelectedIndex = box.Items.Count - 1;
        }
        box.SelectionChanged += (_, _) => { if (box.SelectedItem is ComboBoxItem { Tag: T selected }) choose(selected); };
        box.PreviewMouseWheel += (_, e) =>
        {
            if (e.Handled || box.IsDropDownOpen) return;
            e.Handled = true;
            (System.Windows.Media.VisualTreeHelper.GetParent(box) as UIElement)?.RaiseEvent(
                new MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta) { RoutedEvent = MouseWheelEvent });
        };
        return box;
    }

    private void ChangeRule(int index, Func<LateRule, LateRule> edit)
    {
        model.Touch(Reminder.Field.Late);
        model.ChangeRule(index, edit);
        Refresh();
    }

    private void Rebuild(Border region, Action build)
    {
        var focus = LiveFocus.Capture(region);
        build();
        Refresh();
        focus?.Restore(region);
    }

    private void ForgetProblems(Border region) => problems.RemoveAll(problem => region.IsAncestorOf(problem.Element));

    private PDField Field(string name, string value, Func<Reminder, string, Reminder> change, Reminder.Field field,
        double width, bool mono = false, string hint = "", UIElement? button = null)
    {
        var line = new PDField(name, value, text => EditField(field, r => change(r, text)), width: width, mono: mono, hint: hint, button: button);
        WatchFocus(line.Box, field);
        problems.Add((field, line));
        return line;
    }

    private PDBlock Area(string name, string value, Func<Reminder, string, Reminder> change, Reminder.Field field, bool code = true, bool showLabel = true)
    {
        var editor = new PDEditor(name, value, text => EditField(field, r => change(r, text)), code: code);
        WatchFocus(editor, field);
        problems.Add((field, editor));
        return new PDBlock(showLabel ? V(5, Text(name, PDFont.Body), editor) : editor);
    }

    private void WatchFocus(FrameworkElement control, Reminder.Field field) => control.IsKeyboardFocusWithinChanged += (_, _) =>
    {
        if (control.IsKeyboardFocusWithin || !form.IsEnabled) return;
        model.Touch(field);
        Refresh();
    };

    private void EditField(Reminder.Field field, Func<Reminder, Reminder> change)
    {
        model.Touch(field);
        Edit(change);
    }

    private TextBlock ProblemLine(Reminder.Field field)
    {
        var line = Text("", PDFont.SmallStrong, PDColor.RoleInk(PDRole.Fix), wrap: true);
        AutomationProperties.SetLiveSetting(line, AutomationLiveSetting.Polite);
        problems.Add((field, line));
        return line;
    }

    private void Refresh()
    {
        var readOnly = model.ReadOnly || running;
        if (shownReadOnly != readOnly)
        {
            shownReadOnly = readOnly;
            form.IsEnabled = !readOnly;
            facts.IsEnabled = !running;
        }
        reload.Visibility = model.SavedChanged ? Visibility.Visible : Visibility.Collapsed;
        reloadButton.IsEnabled = model.CanReload && !running;
        var errors = model.ReadOnly ? [] : model.VisibleProblems().ToArray();
        foreach (var (field, element) in problems)
        {
            var words = field == Reminder.Field.When && timeProblem.Length > 0 ? timeProblem
                : string.Join("\n", errors.Where(error => error.Field == field).Select(error => error.Message));
            switch (element)
            {
                case PDLine line: line.Problem = words; break;
                case PDEditor editor: editor.Problem = words; break;
                case TextBlock text:
                    text.Text = words;
                    text.Visibility = words.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
                    break;
            }
        }

        var problem = error ?? model.Refusal ?? StatusPanelView.FileBanner(store);
        if (problem != shownError)
        {
            shownError = problem;
            refusal.Visibility = problem is null ? Visibility.Collapsed : Visibility.Visible;
            refusal.Text = problem ?? "";
            refusal.ToolTip = problem;
            if (problem is not null) MainView.Announce(refusal, problem);
        }
        RefreshFacts();

        var buttons = model.Buttons.Select(button => button.Kind switch
        {
            ActionKind.Save when timeProblem.Length > 0 => button with { Enabled = false },
            ActionKind.Run when pendingTime || timeProblem.Length > 0 => button with { Enabled = false },
            _ => button,
        }).ToValueList();
        if (buttons == buttonState) return;
        buttonState = buttons;
        var focus = LiveFocus.Capture(footer);
        startActions.Children.Clear();
        endActions.Children.Clear();
        foreach (var descriptor in buttons)
        {
            var glyph = descriptor.Kind == ActionKind.CopyForAgent
                ? descriptor.Label == Store.CopyForAgentTitle ? PDGlyph.Copy : PDGlyph.Check : null;
            var item = new PDButton(descriptor.Label, () => Invoke(descriptor.Kind), descriptor.Tip ?? descriptor.Label,
                descriptor.Prominent ? PDButtonKind.Filled : PDButtonKind.Quiet, small: true, glyph: glyph)
            {
                IsEnabled = descriptor.Enabled && !running,
                IsDefault = descriptor.Prominent,
            };
            AutomationProperties.SetAutomationId(item, descriptor.Kind.ToString());
            var side = descriptor.Kind is ActionKind.Run or ActionKind.CopyForAgent ? startActions : endActions;
            side.Children.Add(item);
        }
        focus?.Restore(footer);
    }

    private void RefreshFacts()
    {
        var from = model.FromSession();
        var current = model.Info();
        var org = model.Original;
        var log = org is null ? null : store.OutputLog(org);
        if (from == originFacts && current == infoFacts && log == output) return;
        (originFacts, infoFacts, output) = (from, current, log);
        facts.Child = V(12, from.Count == 0 ? null : new PDGroup("From session", from.Select(fact =>
            Fact(fact, fact.Label switch
            {
                "Session ID" => Button("Copy Session ID", async () =>
                {
                    error = await Copy(fact.Value) ? null : Store.ClipboardBusy;
                    if (error is null) MainView.Announce(facts, "Copied");
                    Refresh();
                }, glyph: PDGlyph.Copy),
                "Folder" when org?.OriginCwd is { } folder => Button("Show in File Explorer", () =>
                {
                    if (!ExplorerSelection.SelectFolder(folder, store.Home))
                    {
                        error = "Couldn’t select the folder in File Explorer.";
                        Refresh();
                    }
                }, "Select this folder in File Explorer", PDGlyph.Folder),
                _ => null,
            })).ToArray()), current.Count == 0 ? null : new PDGroup("Info", current.Select(fact =>
                Fact(fact, fact.Label == "Last run" && log is not null && org is not null
                    ? Button("Show Output", () => store.ShowOutput(org.Id)) : null)).ToArray()));
    }

    private static UIElement Fact(PanelFact fact, UIElement? button) => new PDBlock(V(4, Text(fact.Label, PDFont.SmallStrong),
        new PDSelectable(fact.Value, fact.Label is "ID" or "Session ID" or "Folder" or "Launched session" ? PDFont.Code : PDFont.Body)
        { TextWrapping = TextWrapping.Wrap }.Named(fact.Label), button));

    private async void Invoke(ActionKind kind)
    {
        if (running) return;
        switch (kind)
        {
            case ActionKind.Close: close(null); return;
            case ActionKind.Save: if (timeProblem.Length == 0 && model.Save()) { close(null); return; } break;
            case ActionKind.Reopen:
                var keepDraft = HasUnsavedChanges;
                if (model.Reopen(keepDraft))
                {
                    error = null;
                    if (!keepDraft && !model.ReadOnly && Window.GetWindow(this) is { } window && window.Content == this)
                    {
                        var refreshed = new ReminderEditor(store, this.request, close, model.Recents);
                        window.Title = refreshed.Heading;
                        window.Content = refreshed;
                        return;
                    }
                }
                else error = store.ChangeRefusal;
                break;
            case ActionKind.Duplicate: if (model.Duplicate() is { } request) { close(request); return; } break;
            case ActionKind.CopyForAgent: error = null; await model.CopyForAgent(); break;
            case ActionKind.Run:
                if (pendingTime || timeProblem.Length > 0) return;
                running = true;
                buttonState = null;
                Refresh();
                try
                {
                    if (await model.RunNow() && !HasUnsavedChanges && IsLoaded) { close(null); return; }
                }
                finally
                {
                    running = false;
                    buttonState = null;
                }
                break;
        }
        Refresh();
    }

    internal static Task<bool> Copy(string words)
    {
        var copied = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            // OLE clipboard calls need an STA. Make one attempt at a time so both the
            // write and flush share this retry budget.
            for (var attempt = 0; attempt < 5; attempt++)
            {
                try
                {
                    System.Windows.Forms.Clipboard.SetDataObject(words, true, 0, 0);
                    copied.SetResult(true);
                    return;
                }
                catch (ExternalException) when (attempt < 4) { Thread.Sleep(100); }
                catch (ExternalException) { break; }
            }
            copied.SetResult(false);
        }) { IsBackground = true, Name = "Clipboard" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return copied.Task;
    }

    internal static PDLine Toggle(string title, string symbol, bool value, Action<bool> changed)
    {
        var box = new CheckBox { IsChecked = value }.Named(title);
        box.SetResourceReference(StyleProperty, "PD.Switch");
        box.Checked += (_, _) => changed(true);
        box.Unchecked += (_, _) => changed(false);
        return new PDLine(title, control: box, glyph: AppLook.Glyph(symbol));
    }

    private static PDButton Button(string name, Action clicked, string? tip = null, string? glyph = null, bool menu = false) =>
        new(name, clicked, tip ?? name, small: true, glyph: glyph, menu: menu) { HorizontalAlignment = HorizontalAlignment.Left };
}
