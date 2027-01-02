using System.IO;
using System.Windows;
using System.Windows.Threading;
using PadinaDesign;
using PadinaKit;
using static PadinaDesign.PD;

namespace AgentReminders.App;

internal sealed class KitParts : IDisposable
{
    internal const string Slug = "agentreminders-windows";
    internal const string Repository = "https://github.com/roypadina/AgentReminders-Windows";
    internal const string UsageNever = "Never reminder titles, prompts, commands, notes, session IDs, folders, server addresses or topics.";
    private const string InstalledKey = "supportInstallDate";
    internal const int Build = 1;
    private static readonly Uri TipAddress = new("https://ko-fi.com/roypadina");

    private readonly AppHost host;
    private readonly Store store;
    private readonly KitStore kept;
    private readonly UpdateWindow updateWindow;
    private readonly IDisposable updateHistory;
    private readonly bool installedCopy;
    private readonly DispatcherTimer contactDelay = new() { Interval = TimeSpan.FromSeconds(10) };
    private DateTimeOffset? actedAt, planned, installed;
    private bool begun;
    private PDPopup? feedbackPreview;

    internal KitParts(Application app, AppHost host, Store store, bool installedCopy)
    {
        (this.host, this.store, this.installedCopy) = (host, store, installedCopy);
        var built = KitApp.From(typeof(KitParts).Assembly, AppLook.Name, Slug, Repository, AppHome.Folder);
        App = installedCopy ? built : built with { UpdateFeed = null, UpdateKey = null, FeedbackEndpoint = null };
        kept = store.AppMode == Store.Mode.Demo || !installedCopy && !AppHome.IsTest ? new KitStore(null) : KitStore.For(App);
        FileWindow.Start(kept);
        // Every model mutation is saved before its effect. The quit handler releases the watch and timers after setup starts.
        Updater = new(App, kept, UpdateWindow.Host(app, () => store.BusyWith ?? (host.HasUnsavedEditor ? "a reminder has unsaved changes" : Cards?.Report.BusyWith), _ => Task.CompletedTask, host.End));
        updateWindow = new(Updater);
        updateHistory = NoticeUpdates.Record(store.History, Updater);
        Usage = new(App, kept, Build, () => Updater.ForUsageData, KitApps.UninstallKeys,
            appSettings: () => store.UsageSettings(host.StartsWithWindows))
        {
            AwaitingWelcome = Json.AsFlag(store.Preference("didShowWelcome")) is not true,
        };
        Guide = new(App, kept, new(GuidePages.Tour, GuidePages.News, () => host.BusyForGuide, Changelog: GuideChangelog()));
        Guide.OpenedByUser += news => Usage.Count(news ? UsageCounter.WhatsNewOpened : UsageCounter.GuideOpened);
        Cards = new(App, kept, Usage, TipAddress, Build, () => store.FeedbackDiagnostics(),
            supporterNote: "Tipped on Ko-fi? Add your Ko-fi name and your request goes to the front of my queue.");
        if (installedCopy) Cards.Report.KeepDraft();
        store.UsageCounted += Count;
        store.UsageTick += SendUsage;
        store.ManualAction += Acted;
        store.LaunchFailed += Failed;
        contactDelay.Tick += (_, _) => TryCard();
    }

    internal KitApp App { get; }
    internal Updater Updater { get; }
    internal UsageData Usage { get; }
    internal Guide Guide { get; }
    internal ContactCards Cards { get; }

    internal static string GuideChangelog()
    {
        using var stream = typeof(KitParts).Assembly.GetManifestResourceStream("CHANGELOG.md")!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    internal async Task Begin(UpdateOutcome? outcome, bool ranBefore, bool silent)
    {
        installed = kept.Date(InstalledKey);
        if (installed is null)
        {
            installed = store.CurrentTime;
            kept.Set(InstalledKey, installed.Value);
        }
        // An installer rollback must be recorded before the automatic check can run.
        if (outcome is not null) await Updater.ApplyOutcome(outcome);
        if (host.IsEnding) return;
        begun = true;
        Updater.Start();
        Guide.Start(ranBefore, silent);
        SendUsage();
    }

    internal async Task InstallUpdate()
    {
        await Updater.CheckNow();
        if (!host.IsEnding) await Updater.Install();
    }

    internal void MakeWay()
    {
        CancelAttempt();
        Cards.Close();
        feedbackPreview?.Close();
        feedbackPreview = null;
    }

    private void Acted() => actedAt = store.CurrentTime;
    private void Failed() { actedAt = null; CancelAttempt(); }
    private void Count(string name) => Usage.Count(name);

    internal void PanelClosed(TimeSpan duration)
    {
        CancelAttempt();
        if (!begun || !installedCopy || host.IsEnding || host.IsLocked) return;
        var now = store.CurrentTime;
        if (duration < TimeSpan.FromSeconds(2) || now - actedAt is not { TotalHours: >= 0 and < 4 } ||
            store.Reminders.Any(r => r.AwaitsAgent(now)) || store.Panels.View.Item?.Kind == NoticeKind.Mark ||
            store.Panels.View.Rows.Any(row => row.Item.Kind == NoticeKind.Mark)) return;
        actedAt = null;
        if (!Calm(now)) return;
        planned = now;
        contactDelay.Start();
    }

    private bool Calm(DateTimeOffset now) => !store.IsPaused && !store.Due.Any() && store.Panels.IsEmpty &&
        store.Launching.Count == 0 && store.BusyWith is null && !store.Upcoming.Any(r => r.FireAt - now < TimeSpan.FromMinutes(5));

    private void CancelAttempt() { contactDelay.Stop(); planned = null; }

    private void TryCard()
    {
        var now = store.CurrentTime;
        var age = now - planned;
        CancelAttempt();
        if (host.IsEnding || host.IsLocked || age is not { TotalSeconds: >= 0 and < 30 } ||
            host.BusyForCard || Guide.IsShowing || Guide.QuietForSupport(now) || !Calm(now) || !DesktopQuiet.Read().Settled)
            return;
        var acted = store.RemindersActedOn;
        Cards.MaybeShow(new(now, installed, App.Version, acted, acted, Calm: true)
        {
            FeedbackMinUses = 10,
            SupportUsesNeeded = 5,
        }, () => Receipt(acted, installed ?? now));
    }

    internal static SupportReceipt Receipt(int acted, DateTimeOffset since) =>
        new($"{acted:N0} reminders acted on since {SupportReceipt.Date(since)}. ⏰",
            [("Price paid", "$0.00")], "Agent Reminders is free, open source and made by one person. Tip the human behind the reminders?",
            "I only ask after you act on a reminder, at most 3× a year for a tip.");

    // The current Kit offers automatic feedback only. This Shift menu preview records no ask or answer.
    internal void PreviewFeedback()
    {
        MakeWay();
        var body = new PDPane(new PDGroup("Agent Reminders is actively developed",
            new PDBlock(Text("Found a bug, or missing a feature?", PDFont.Body, wrap: true)),
            new PDBlock(new PDFlow(6, [
                new PDButton("Report a Bug", host.ReportBug, "Open a bug report", small: true),
                new PDButton("Request a Feature", host.RequestFeature, "Open a feature request", small: true),
                new PDButton("Not Now", () => feedbackPreview?.Close(), "Close the preview", small: true),
                new PDButton("Don't Ask Again", () => feedbackPreview?.Close(), "Close the preview", small: true)
            ]))));
        feedbackPreview = PDPopup.Preview(new(new PDSign(PDRole.News, new PDIcon(PDGlyph.Chat)), "Feedback for Agent Reminders")
        {
            Look = PDPopupLook.Own,
            Body = body,
        }, 300);
    }

    private void SendUsage()
    {
        if (!begun || installed is null || !Usage.HasEndpoint) return;
        var now = store.CurrentTime;
        Usage.Start(now); // The kit records launches and unclean exits, once each.
        _ = Usage.SendIfDueAsync(now, installed);
    }

    public void Dispose()
    {
        updateHistory.Dispose();
        begun = false;
        store.UsageCounted -= Count;
        store.UsageTick -= SendUsage;
        store.ManualAction -= Acted;
        store.LaunchFailed -= Failed;
        MakeWay();
        Guide.Dispose();
        updateWindow.Dispose();
        Updater.Dispose();
        Usage.Stop();
    }
}
