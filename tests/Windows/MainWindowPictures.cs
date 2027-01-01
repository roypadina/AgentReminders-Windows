using System.Windows;
using System.Windows.Threading;
using AgentReminders.App;
using PadinaDesign;
using MainPage = AgentReminders.App.MainView;

namespace AgentReminders.Tests;

public sealed class MainWindowPictures
{
    [Fact]
    public async Task MainStates()
    {
        if (!OperatingSystem.IsWindows()) return;
        await WpfHost.Run(async () =>
        {
            using var sample = Fixtures.AutomationStore(new Clock(), windows: new WpfHost.FakeClipboard());
            sample.Main.SetFilter(sample, MainFilter.All);
            sample.Main.SetGroup(sample, MainGroup.Session);
            sample.Change(null, list => list.Add(ReminderTestSupport.Sample("ab000001",
                "בדיקת התזכורת בחלון הראשי — סקירת דוח הבדיקות והשלמת המשימות הפתוחות", sample.Now.Plus(900))));
            WpfHost.Save("main-window", () => MainPicture(sample), 820, 640);
            await sample.CopyForAgent("4d5e6f70");
            WpfHost.Save("main-window-copied", () => MainPicture(sample), 820, 640);
            sample.Main.SetSearch(sample, "nothing-match");
            WpfHost.Save("main-window-no-results", () => MainPicture(sample), 740, 500);

            using var empty = Fixtures.EmptyStore(new Clock());
            WpfHost.Save("main-window-empty", () => MainPicture(empty), 740, 500);
            foreach (var filter in Enum.GetValues<MainFilter>().Where(filter => filter != MainFilter.Upcoming))
            {
                empty.Main.SetFilter(empty, filter);
                WpfHost.Save($"main-window-empty-{filter.Raw()}", () => MainPicture(empty), 740, 500);
            }

            using var home = new TestFolder();
            using var broken = new Store(new ReminderStore(home.Write("{", "reminders.json"), repair: false), Store.Mode.Fixture, false, clock: new Clock());
            broken.Tick();
            Assert.True(broken.ChangesOff);
            WpfHost.Save("main-window-file-problem", () => MainPicture(broken), 740, 500);
        });
    }

    [Fact]
    public async Task QuitQuestions()
    {
        if (!OperatingSystem.IsWindows()) return;
        await WpfHost.Run(() =>
        {
            foreach (var (name, title, text) in new[]
            {
                ("quit-unsaved", "Quit Without Saving?", "The reminder in the editor has changes that are not saved."),
                ("quit-running", "Quit While a Reminder Runs?", "Not finished: “Back up the notes folder”. Quitting stops a running command and loses its result, and what still waits for its turn will not run by itself. The reminder in the editor has changes that are not saved."),
            })
                WpfHost.Save(name, () => QuitQuestion.Page(title, text, new PDButton("Cancel", () => { }, "Keep Agent Reminders open (Esc)"),
                    new PDButton("Quit Anyway", () => { }, "Quit Agent Reminders now", PDButtonKind.Danger)), 460, 250);
            return Task.CompletedTask;
        });
    }

    [Fact]
    public async Task EditorSheets()
    {
        if (!OperatingSystem.IsWindows()) return;
        await WpfHost.Run(async () =>
        {
            using var store = Fixtures.AutomationStore(new Clock(), windows: new WpfHost.FakeClipboard());
            WpfHost.Save("editor-new", () => Editor(), 665, 690);
            WpfHost.Save("editor", () => Editor("1a2b3c4d"), 665, 690);
            await store.CopyForAgent("1a2b3c4d", Store.CopyFeedback.Editor);
            WpfHost.Save("editor-copied", () => Editor("1a2b3c4d"), 665, 690);
            WpfHost.Save("editor-resume", () => Editor("7a3c9eb2", section: "Session"), 665, 690);
            WpfHost.Save("editor-remind", () => Editor("8b4daf03"), 665, 690);
            WpfHost.Save("editor-from-session", () => Editor("4d5e6f70", section: "From session"), 665, 690);
            WpfHost.Save("editor-command-auto", () => Editor("c0de0001", section: "Command"), 665, 690);
            WpfHost.Save("editor-late-rules", () => Editor("c0de0004", section: "If it runs late"), 665, 690);
            WpfHost.Save("editor-closed", () => Editor("6f2b8da1"), 665, 690);
            var draft = ReminderTestSupport.Sample("abcd0001",
                "בדיקת תזכורת — אחרי שהבדיקות מסתיימות, לעבור על הדוח הארוך ולשמור את הממצאים", store.Now.Plus(900)) with
            {
                Push = true, Notes = "הערות לתזכורת. יש לבדוק את השעה ואת הפעולה לפני שממשיכים.",
            };
            WpfHost.Save("editor-send-to-phone", () => Editor(template: draft), 665, 740);

            FrameworkElement Editor(string? id = null, Reminder? template = null, string? section = null)
            {
                var view = new ReminderEditor(store, new(id, template), _ => { });
                if (section is not null)
                    view.Loaded += (_, _) => view.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
                        LiveFocus.Descendants(view).OfType<PDGroup>().FirstOrDefault(group => group.Title == section)?.BringIntoView());
                return view;
            }
        });
    }

    [Fact]
    public async Task SettingsPages()
    {
        if (!OperatingSystem.IsWindows()) return;
        await WpfHost.Run(() =>
        {
            using var store = Fixtures.AutomationStore(new Clock());
            var host = new MainWindowsTests.Host();
            foreach (var (page, name) in new[]
            {
                (SettingsPage.General, "settings-general"), (SettingsPage.PopUps, "settings-popups"),
                (SettingsPage.Sessions, "settings-sessions"), (SettingsPage.Agents, "settings-agents"),
                (SettingsPage.Phone, "settings-phone"),
            })
                WpfHost.Save(name, () => new SettingsViews(store, host, page).Root, 820, 690);

            store.SetPreference(LaunchSettings.Key.Launcher, Launcher.Custom.Raw());
            store.SetPreference(LaunchSettings.Key.CustomCommand, "wezterm start");
            WpfHost.Save("settings-sessions-custom", () => new SettingsViews(store, host, SettingsPage.Sessions).Root, 820, 690);
        });
    }

    private static MainPage MainPicture(Store store)
    {
        var host = new MainWindowsTests.Host();
        return new(store, host, new MainWindows(store, host));
    }
}
