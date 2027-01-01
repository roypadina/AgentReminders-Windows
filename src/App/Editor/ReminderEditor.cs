using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Microsoft.Win32;
using PadinaDesign;
using PadinaKit;
using static PadinaDesign.PD;

namespace AgentReminders.App;

internal sealed class ReminderEditor : ContentControl
{
    private readonly Store store;
    private readonly EditorModel model;
    private readonly Action<EditorRequest?> close;
    private readonly PDStack form = V(12);
    private readonly Border actionDetails = new();
    private readonly Border lateDetails = new();
    private readonly Border facts = new();
    private readonly Border refusal = new() { Visibility = Visibility.Collapsed };
    private readonly PDFlow footer = new(8);
    private readonly PDField title;
    private readonly PDDateTime due;
    private readonly PDRadios<ReminderAction> radios;
    private readonly List<(Reminder.Field Field, FrameworkElement Element)> problems = [];
    private ValueList<ActionButton>? buttonState;
    private ValueList<PanelFact>? originFacts, infoFacts;
    private bool? shownReadOnly;
    private bool running;
    private string? error, shownError, output;

    internal string Heading => model.Heading;

    internal ReminderEditor(Store store, EditorRequest request, Action<EditorRequest?> close,
        IEnumerable<ClaudeSessions.RecentSession>? recent = null)
    {
        (this.store, this.close) = (store, close);
        model = new(store, request, recent);
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        VerticalContentAlignment = VerticalAlignment.Stretch;
        title = Field("Title", model.Draft.Title, (r, value) => r with { Title = value }, Reminder.Field.Title, 265);
        var notes = Area("Notes", model.Draft.Notes, (r, value) => r with { Notes = value }, Reminder.Field.Notes, false);
        // The picker leaves an existing past due time alone. EditorModel checks any changed time against the current clock.
        due = new PDDateTime("Due", model.Draft.DueAt, DateTimeOffset.MinValue, value => Edit(r => r with { DueAt = value }));
        var quick = new PDFlow(6, Remind.Quick.Select(option => Button(EditorModel.QuickTitle(option), () =>
        {
            model.Quick(option);
            due.Value = model.Draft.DueAt;
            Refresh();
        })).ToArray());
        radios = new PDRadios<ReminderAction>("Action", Enum.GetValues<ReminderAction>().Select(action =>
            new PDRadios<ReminderAction>.Option(action, EditorModel.ActionTitle(action))), model.Draft.Action, action =>
        {
            model.Update(r => r with { Action = action });
            BuildAction();
            BuildRules();
            Refresh();
        });
        form.Children.Add(new PDGroup("", title, notes));
        form.Children.Add(new PDGroup("", due, ProblemLine(Reminder.Field.When), new PDBlock(quick)));
        form.Children.Add(new PDGroup("Action", new PDBlock(radios)));
        form.Children.Add(actionDetails);
        form.Children.Add(new PDGroup("", model.PhoneCaption, null,
            new PDToggle("Send to phone", model.Push, on => Edit(r => r with { Push = on }))));
        form.Children.Add(lateDetails);

        Content = new PDSetupSheet(model.Heading, "", V(12, refusal, form, facts), [], footer, scrolls: true);
        Loaded += (_, _) =>
        {
            store.Changed += Refresh;
            Refresh();
            if (!model.ReadOnly) title.Box.Focus();
        };
        Unloaded += (_, _) => store.Changed -= Refresh;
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
            var agent = new PDPicker<AgentKind>("Agent", Enum.GetValues<AgentKind>().Select(value => (value, value.Title())), draft.Agent, value =>
            {
                model.Update(r => r with { Agent = value });
                Rebuild(actionDetails, BuildAction);
            });
            PDField? session = null;
            UIElement? recents = null;
            if (draft.Action == ReminderAction.Resume)
            {
                session = Field("Session ID", draft.SessionID ?? "", (r, value) => r with { SessionID = value.Length == 0 ? null : value },
                    Reminder.Field.Session, 250, mono: true);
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
                    }, "Choose a recent Claude Code session");
                    recents = new PDLine("Recent sessions", control: recentButton);
                }
            }

            groups.Children.Add(new PDGroup("Session", agent, session, recents, folder,
                Area("Prompt", draft.Prompt, (r, value) => r with { Prompt = value }, Reminder.Field.Prompt, false),
                new PDToggle("Close the session when done", draft.CloseWhenDone, value => Edit(r => r with { CloseWhenDone = value }),
                    LaunchPlanner.BuiltInClose(store.Settings.Launcher))));
        }
        if (draft.Action == ReminderAction.Command)
            groups.Children.Add(new PDGroup("Command", EditorModel.CommandCaption, null,
                Area("Command", draft.Command, (r, value) => r with { Command = value }, Reminder.Field.Command), folder));
        if (model.ShowAuto)
            groups.Children.Add(new PDGroup("", model.AutoCaption, null,
                new PDToggle("Run automatically", draft.Auto, value => Edit(r => r with { Auto = value })),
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
        lines.Add(new PDBlock(new PDButton("Add Rule", () =>
        {
            model.AddRule();
            Rebuild(lateDetails, BuildRules);
        }, "Add what happens when it is this late", small: true, glyph: PDGlyph.Add) { IsEnabled = model.CanAddRule }));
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
            value => ChangeRule(index, draft => draft with { After = (value ?? 1) * seconds }));
        var units = new PDPicker<LateUnit>("Unit", Enum.GetValues<LateUnit>().Select(value => (value, value.ToString())), unit, value =>
        {
            model.ChangeRule(index, draft => draft with
            {
                After = Math.Clamp(Math.Round(draft.After / seconds, MidpointRounding.AwayFromZero) * EditorModel.Seconds(value),
                    When.MinDuration, When.MaxDuration),
            });
            Rebuild(lateDetails, BuildRules);
        });
        var then = new PDPicker<LateRule.Kind>("Then", Enum.GetValues<LateRule.Kind>().Select(value => (value, EditorModel.RuleTitle(value))),
            rule.Then, value =>
            {
                model.ChangeRule(index, draft => new LateRule(draft.After, value, draft.Text));
                Rebuild(lateDetails, BuildRules);
            });
        var remove = Button("Remove Rule", () =>
        {
            model.RemoveRule(index);
            Rebuild(lateDetails, BuildRules);
        }, "Remove this rule");
        AutomationProperties.SetAutomationId(units.Box, $"late-unit-{index}");
        AutomationProperties.SetAutomationId(then.Box, $"late-then-{index}");
        AutomationProperties.SetAutomationId(remove, $"late-remove-{index}");
        body.Children.Add(new PDFlow(8, after, units));
        body.Children.Add(then);
        if (rule.Then is LateRule.Kind.Prompt or LateRule.Kind.Command)
        {
            var name = rule.Then == LateRule.Kind.Prompt ? "Prompt instead" : "Command instead";
            body.Children.Add(new PDEditor(name, rule.Text, value =>
                ChangeRule(index, draft => new LateRule(draft.After, draft.Then, value)), 64));
        }
        body.Children.Add(remove);
        return new PDBlock(body);
    }

    private void ChangeRule(int index, Func<LateRule, LateRule> edit)
    {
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
        var line = new PDField(name, value, text => Edit(r => change(r, text)), width: width, mono: mono, hint: hint, button: button);
        problems.Add((field, line));
        return line;
    }

    private PDBlock Area(string name, string value, Func<Reminder, string, Reminder> change, Reminder.Field field, bool code = true)
    {
        var editor = new PDEditor(name, value, text => Edit(r => change(r, text)), code: code);
        problems.Add((field, editor));
        return new PDBlock(V(5, Text(name, PDFont.Body), editor));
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
        if (shownReadOnly != model.ReadOnly)
        {
            shownReadOnly = model.ReadOnly;
            form.IsEnabled = !model.ReadOnly;
        }
        var errors = model.ReadOnly ? [] : model.Problems;
        foreach (var (field, element) in problems)
        {
            var words = string.Join("\n", errors.Where(error => error.Field == field).Select(error => error.Message));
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
            refusal.Child = problem is null ? null : new PDBanner(problem);
            if (problem is not null) MainView.Announce(refusal, problem);
        }
        RefreshFacts();

        var buttons = model.Buttons;
        if (buttons == buttonState) return;
        buttonState = buttons;
        var focus = LiveFocus.Capture(footer);
        footer.Children.Clear();
        foreach (var descriptor in buttons)
        {
            var item = new PDButton(descriptor.Label, () => Invoke(descriptor.Kind), descriptor.Tip ?? descriptor.Label,
                descriptor.Prominent ? PDButtonKind.Filled : PDButtonKind.Quiet, small: true)
            {
                IsEnabled = descriptor.Enabled && !running,
                IsDefault = descriptor.Prominent,
            };
            AutomationProperties.SetAutomationId(item, descriptor.Kind.ToString());
            footer.Children.Add(item);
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
                "Session ID" => Button("Copy Session ID", () => Copy(fact.Value, facts)),
                "Folder" when org?.OriginCwd is { } folder => Button("Show in File Explorer", () =>
                {
                    if (!ExplorerSelection.SelectFolder(folder, store.Home))
                    {
                        error = "Couldn’t select the folder in File Explorer.";
                        Refresh();
                    }
                }, "Select this folder in File Explorer"),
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
            case ActionKind.Save: if (model.Save()) { close(null); return; } break;
            case ActionKind.Reopen:
                if (model.Reopen()) { close(null); return; }
                error = store.ChangeRefusal;
                break;
            case ActionKind.Duplicate: if (model.Duplicate() is { } request) { close(request); return; } break;
            case ActionKind.CopyForAgent: model.CopyForAgent(); break;
            case ActionKind.Run:
                running = true;
                buttonState = null;
                Refresh();
                try
                {
                    if (await model.RunNow()) { close(null); return; }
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

    internal static bool Copy(string words, FrameworkElement caller)
    {
        try { Clipboard.SetText(words); }
        catch (ExternalException) { return false; }
        MainView.Announce(caller, "Copied");
        return true;
    }

    private static PDButton Button(string name, Action clicked, string? tip = null) =>
        new(name, clicked, tip ?? name, small: true);
}
