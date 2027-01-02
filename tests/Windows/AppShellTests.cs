using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using AgentReminders.App;
using PadinaDesign;
using PadinaKit;
using static PadinaDesign.PD;

namespace AgentReminders.Tests;

public sealed class AppShellTests
{
    [Fact]
    public void TheUsagePromiseIsASentenceOfItsOwn()
    {
        // The kit puts it between two sentences about what is sent.
        Assert.StartsWith("Never ", KitParts.UsageNever);
        Assert.EndsWith(".", KitParts.UsageNever);
    }

    [Fact]
    public void StartsOnlyHandOnKnownMessages()
    {
        Assert.Equal("", Program.Message([]));
        Assert.Equal("", Program.Message(["--unknown"]));
        Assert.Equal("--quit", Program.Message(["--quit"]));
        Assert.Equal("--install-update", Program.Message(["--install-update"]));
        Assert.True(Program.IsSilent(Program.Message(["--background"])));
        Assert.False(Program.IsSilent(Program.Message(["--updated-from", "0.6.0"])));
        var rollback = Program.Message(["--update-failed", "0.7.0", "--background"]);
        Assert.Equal(new UpdateOutcome("0.7.0", true), Program.Outcome(rollback));
        Assert.True(Program.IsSilent(rollback));
        Assert.Null(Program.Outcome("--update-failed 0.7.0 --some-other-flag"));
        Assert.Equal("", Program.Message(["--updated-from", "bad\nversion"]));
    }

    [Fact]
    public void TourAndUpdateNewsFollowTheGuideRules()
    {
        Assert.Equal(10, GuidePages.Tour.Count);
        Assert.Equal(2, GuidePages.News.Count);
        var page = Assert.Single(GuidePages.News, page => page.Id == "update-notices");
        var history = Assert.Single(GuidePages.News, page => page.Id == "notification-history");
        Assert.Equal("0.8.0", history.Introduced);
        Assert.Contains(GuidePages.Tour, tour => tour.Id == history.ShowInGuide && tour.Introduced == "0.8.0");
        var tour = Assert.Single(GuidePages.Tour, tour => tour.Id == page.ShowInGuide);
        Assert.Equal("popup-styles", tour.Id);
        Assert.Contains("drag", page.Text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("drag", tour.Text, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(GuideRules.Check(GuidePages.Tour, GuidePages.News));
        Assert.Contains("## [0.7.0]", KitParts.GuideChangelog());
    }

    [Fact]
    public void TrayUsesTheCachedOfferEvenWithUpdatePopupsOff()
    {
        var app = new KitApp
        {
            Name = AppLook.Name, Slug = KitParts.Slug, Version = "0.7.0", DataFolder = "",
            Repo = new("https://example.invalid/reminders"), UpdateFeed = new("https://example.invalid/appcast.xml"),
            UpdateKey = "test only",
        };
        var kept = new KitStore(null);
        kept.Set("updates.offeredVersion", "0.9.0.0");
        kept.Set("updates.offeredVersionText", "0.9.0");
        var host = new UpdaterHost(() => null, _ => Task.CompletedTask, () => { }, run => run(), () => TimeSpan.Zero);
        using var updater = new Updater(app, kept, host) { CheckAutomatically = false, PopUp = UpdatePopUp.Never };
        Assert.Null(updater.State.Version);
        Assert.Equal("0.9.0", updater.OfferedVersion);
        var entry = StatusItem.UpdateCommand(updater, Nothing);
        Assert.Equal("Install Update 0.9.0…", entry.Title);
        Assert.True(entry.Enabled);
        Assert.NotNull(entry.Run);
        Assert.Equal(UpdateMenu.Entry(updater).Glyph, entry.Glyph);
        kept.Remove("updates.offeredVersion", "updates.offeredVersionText");
        Assert.Equal("Check for Updates…", StatusItem.UpdateCommand(updater, Nothing).Title);
    }

    [Fact]
    public async Task PanelAndTrayPictures()
    {
        if (!OperatingSystem.IsWindows()) return;
        await WpfHost.Run(async () =>
        {
            using var home = new TestFolder();
            using var sample = Fixtures.SampleStore();
            using var empty = Fixtures.EmptyStore();
            using var varied = Fixtures.SampleStore(windows: new WpfHost.FakeClipboard());
            varied.Change(null, rows => rows.Add(new("019abcd0",
                "בדיקה של גיבוי ותזכורת עם כותרת ארוכה במיוחד · Backup and recovery",
                varied.Now.Plus(-1), varied.Now.Plus(-200), "user")
            {
                Notes = "הערה ארוכה לבדיקת גלישה בשורה. Check the sample recovery and confirm that all files can be read.",
            }));
            await varied.CopyForAgent("1a2b3c4d");
            using var readonlyFile = new Store(new ReminderStore(home.Write("{ invalid", "reminders.json"), repair: false), Store.Mode.Fixture, false);
            Save("status-panel", sample, null);
            Save("status-panel-open", sample, sample.Due.First().Id);
            Save("status-panel-open-middle", sample, "4d5e6f70");
            Save("status-panel-empty", empty, null, 390);
            Save("status-panel-copied", varied, "019abcd0");
            Save("status-panel-file-problem", readonlyFile, null, 390);
            varied.Close(["019abcd0"], ReminderStatus.Done, offerUndo: true);
            Save("status-panel-undo", varied, null);
            varied.Pause(varied.Now.Plus(3600));
            Save("status-panel-paused", varied, null);

            WpfHost.Save("tray", () => new PDFlow(12, [.. from light in new[] { true, false }
                from state in new[] { (false, false, (string?)null), (true, false, null), (true, false, "12"), (true, true, "8") }
                select new Border
                {
                    Padding = new Thickness(8),
                    Background = light ? Brushes.White : Brushes.Black,
                    Child = new Image { Source = TrayPicture.Picture(state.Item1, state.Item2, state.Item3, 24, TrayPicture.InkOn(light)), Width = 24, Height = 24 },
                }]), 445, 50);
        });

        static void Save(string name, Store store, string? expanded, double height = StatusPanel.PanelHeight) =>
            WpfHost.Save(name, () =>
            {
                var panel = new StatusPanel(store, _ => { }, () => [], expanded);
                if (expanded is not null)
                {
                    var size = new Size(StatusPanel.PanelWidth, height);
                    panel.Measure(size);
                    panel.Arrange(new Rect(size));
                    var open = Assert.Single(LiveFocus.Descendants(panel).OfType<PDRow>(), row => row.IsOpen);
                    Assert.Equal(expanded, open.Key);
                    Assert.Single(LiveFocus.Descendants(open).OfType<PDDetails>());
                }
                return panel;
            }, StatusPanel.PanelWidth, height);
    }

    [Fact]
    public async Task DueRowKeepsItsRightAlignedActionsAndKeyboardDetails()
    {
        if (!OperatingSystem.IsWindows()) return;
        await WpfHost.Run(() =>
        {
            using var store = Fixtures.SampleStore(new Clock());
            var panel = new StatusPanel(store, _ => { }, () => []);
            var size = new Size(StatusPanel.PanelWidth, StatusPanel.PanelHeight);
            panel.Measure(size);
            panel.Arrange(new Rect(size));

            var rows = Assert.Single(LiveFocus.Descendants(panel).OfType<PDRows>());
            var row = Assert.Single(LiveFocus.Descendants(rows).OfType<PDRow>(), item => Equals(item.Key, "2b3c4d5e"));
            var controls = LiveFocus.Descendants(row).OfType<PDButton>().ToArray();
            PDButton Find(string name) => Assert.Single(controls, button => AutomationProperties.GetName(button) == name);
            var done = Find("Done");
            var status = Assert.Single(LiveFocus.Descendants(row).OfType<PDPill>());
            var statusCenter = status.TranslatePoint(new Point(0, status.ActualHeight / 2), row);
            var doneCenter = done.TranslatePoint(new Point(done.ActualWidth, done.ActualHeight / 2), row);
            Assert.InRange(Math.Abs(statusCenter.Y - doneCenter.Y), 0, 1);
            Assert.InRange(Math.Abs(row.ActualWidth - row.Padding.Right - row.BorderThickness.Right - doneCenter.X), 0, 1);
            Assert.Equal(Visibility.Hidden, Find("Show Details").Visibility);
            Assert.IsAssignableFrom<IInvokeProvider>(UIElementAutomationPeer.CreatePeerForElement(row)?.GetPattern(PatternInterface.Invoke));
            rows.Select("2b3c4d5e");
            Assert.True(rows.Press(Key.Enter));
            Assert.Equal("2b3c4d5e", store.Revealed);
        });
    }

    [Fact]
    public async Task WelcomeAboutAndGuidePictures()
    {
        if (!OperatingSystem.IsWindows()) return;
        await WpfHost.Run(() =>
        {
            using var home = new TestFolder();
            var usage = MadeUpUsage(home, consent: true);
            var offline = MadeUpUsage(home, consent: false);
            WpfHost.Save("welcome", () => WelcomeWindow.Content(new PDToggle("Start with Windows", false, _ => { }),
                usage, Nothing, Nothing, Nothing), WelcomeWindow.Width, WelcomeWindow.Height);
            WpfHost.Save("welcome-short", () => WelcomeWindow.Content(new PDToggle("Start with Windows", true, _ => { }),
                offline, Nothing, Nothing, Nothing), WelcomeWindow.Width, 410);
            WpfHost.Save("about", () => AboutWindow.Content("0.7.0", Nothing, Nothing, Nothing, Nothing, Nothing), AboutWindow.Width, 640);
            WpfHost.Save("agent-guide", () => AgentGuideWindow.Content(), 740, 540);
            WpfHost.Save("agent-guide-hebrew", () => AgentGuideWindow.Content("בדיקה\n" + AgentSetup.Guide), 550, 400);
            WpfHost.Save("agent-guide-empty", () => AgentGuideWindow.Content(""), 550, 400);
            foreach (var page in GuidePages.Tour.Concat(GuidePages.News))
                WpfHost.Save("guide-" + page.Id, () => GuidePage(page), 560, 540);
            WpfHost.Save("settings-update-ready", GuidePictures.UpdateReady, 550, 0);
        });
    }

    [Fact]
    public async Task TourIllustrationsUseTheAppViews()
    {
        if (!OperatingSystem.IsWindows()) return;
        await WpfHost.Run(() =>
        {
            var panel = Art("tray");
            Assert.Single(panel.OfType<StatusPanel>());
            var capsule = Assert.Single(Art("resume").OfType<AlertPanel>());
            Assert.Equal(PopupStyle.Capsule, capsule.View.Style);
            Assert.True(capsule.View.Expanded);
            var styles = Art("popup-styles");
            Assert.Single(styles.OfType<PopupGroup>());
            var group = Assert.Single(styles.OfType<AlertPanel>(), popup => popup.View.Item?.Kind == NoticeKind.Block);
            Assert.Equal(2, group.View.Rows.Count);
            Assert.Single(Art("add-your-own").OfType<ReminderEditor>());
            var settings = Assert.Single(Art("teach-agents").OfType<PDSettings>());
            Assert.Equal("Agents", settings.Open);
            Assert.Single(LiveFocus.Descendants(settings).OfType<PDPane>());
            var install = LiveFocus.Descendants(settings).OfType<PDButton>()
                .Where(button => AutomationProperties.GetAutomationId(button) is "Claude Code skill" or "Codex AGENTS.md note").ToArray();
            Assert.Equal(2, install.Length);
            Assert.All(install, button => Assert.True(button.IsEnabled));

            static DependencyObject[] Art(string page)
            {
                var art = GuidePages.Tour.Single(candidate => candidate.Id == page).Art();
                var size = new Size(512, 250);
                art.Measure(size);
                art.Arrange(new Rect(size));
                return LiveFocus.Descendants(art).ToArray();
            }
        });
    }

    [Fact]
    public async Task WelcomeKeepsConsentAndActionsReachableInASmallWorkArea()
    {
        if (!OperatingSystem.IsWindows()) return;
        await WpfHost.Run(() =>
        {
            using var home = new TestFolder();
            var usage = MadeUpUsage(home, consent: true);
            PDScreen.MadeUp = new Rect(0, 0, 680, 405);
            var window = WelcomeWindow.Create(() => false, _ => { }, usage, Nothing, Nothing);
            window.WindowStartupLocation = WindowStartupLocation.Manual;
            window.Top = window.Left = 0;
            window.ShowActivated = false;
            try
            {
                window.Show();
                Assert.Empty(PDScreen.Unreachable(window));
                var content = Assert.IsType<DockPanel>(window.Content);
                var controls = LiveFocus.Descendants(content.Children[0]).OfType<PDButton>().ToArray();
                Assert.Equal(2, controls.Length);
                Assert.Single(LiveFocus.Descendants(content.Children[0]).OfType<CheckBox>());
            }
            finally { window.Close(); PDScreen.MadeUp = null; }
        });
    }

    private static UsageData MadeUpUsage(TestFolder home, bool consent) =>
        new(new KitApp
        {
            Name = AppLook.Name, Slug = KitParts.Slug, Repo = new(KitParts.Repository), Version = "0.7.0", DataFolder = home.Path,
            FeedbackEndpoint = consent ? new Uri("https://feedback.example.invalid") : null,
        }, new KitStore(null), 1, () => new(false, false, false), KitApps.UninstallKeys);

    private static FrameworkElement GuidePage(GuidePage page) => V(12,
        new Border { Height = 250, Child = page.Art() }.Color(Border.BackgroundProperty, PDColor.Hero),
        Text(page.Title, PDFont.Page, wrap: true), Text(page.Text, PDFont.Body, wrap: true)).Margin(24, 24, 24, 16);

    private static void Nothing() { }
}
