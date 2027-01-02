namespace AgentReminders.Tests;

using static RunRecord.Actor;
using static RunRecord.Result;

public sealed class RunRecordTests
{
    private static readonly DateTimeOffset Noon = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);
    private static DateTimeOffset At(double seconds) => Noon.AddSeconds(seconds);
    private static Reminder Row(string id = "aaaa0001", double due = 0, double? fire = null) =>
        new(id, "Sample", At(due), Noon, "user") { SnoozedUntil = fire is { } time ? At(time) : null };
    private static RunRecord Decode(string text) => RunRecord.FromJson(Json.Parse(text));

    [Fact]
    public void APlannedTimeSharesAllItsFiresButASnoozeNeedsItsOwn()
    {
        var record = new RunRecord().Begin(Row(due: 0.2, fire: 60.1), User, Ran, At(30.4), out var id);
        Assert.True(record.Blocks(Row(due: 0.8)));
        Assert.True(record.Blocks(Row(due: 0.8, fire: 60.9)));
        Assert.False(record.Blocks(Row(due: 1, fire: 60.9)));
        Assert.False(record.Blocks(Row(due: 0.8, fire: 61)));
        Assert.False(record.Blocks(Row(due: 0.8), except: id));
        Assert.False(record.Blocks(Row("bbbb0002")));
        Assert.Equal(At(30), Assert.Single(record.Runs).At);
    }

    [Fact]
    public void ACutOffRunBlocksSnoozesUntilALaterRunEnds()
    {
        var planned = Row();
        var snoozed = Row(fire: 60);
        var later = Row(fire: 120);
        var record = new RunRecord().Begin(planned, App, Missed, Noon, out var cut)
            .Begin(snoozed, User, Started, At(60), out var click);
        Assert.Equal(Missed, record.Interruption(later));
        Assert.True(record.Blocks(later, except: click));
        Assert.False(record.Blocks(later, except: cut));
        record = record.End(click, Failed);
        Assert.Null(record.Interruption(later));
        Assert.False(record.Blocks(later));
        Assert.True(record.Blocks(planned));
        Assert.True(record.Blocks(snoozed));
        record = record.End(click, null).End(Guid.NewGuid(), Ran);
        Assert.Equal(Missed, record.Interruption(later));
        Assert.True(record.Blocks(later));
        Assert.Equal(cut, Assert.Single(record.Runs).Id);
        record = record.Begin(snoozed, App, Unknown, At(59), out var unknown);
        Assert.Equal(Unknown, record.Interruption(later));
        Assert.True(record.Blocks(later));
        Assert.Null(record.End(unknown, Ran).Interruption(later));
    }

    [Fact]
    public void SpentSlotsCountOnceEachOnTheScheduleAcrossASnooze()
    {
        var record = new RunRecord();
        var row = Row(due: 0.8, fire: 181);
        var repeating = row with { Repeating = new(new Repeat.Rule.Cron(new Cron("* * * * *"))) };
        foreach (var (due, result) in new (double, RunRecord.Result)[]
        {
            (0, Started), (60, Ran), (60.3, Started), (61, Ran), (120.8, Failed), (180, Unknown),
            (240, Missed), (300, Waiting), (360, Doubt), (420, Ran), (480, Failed),
        })
            record = record.Begin(Row(due: due, fire: due + 600), App, result, Noon, out _);
        record = record.Begin(Row("bbbb0002", due: 240), User, Ran, Noon, out _);
        Assert.True(record.IsSpent(row));
        Assert.False(record.IsSpent(Row(due: 240)));
        Assert.False(record.IsSpent(Row(due: 300)));
        Assert.False(record.IsSpent(Row(due: 360)));
        Assert.Equal([At(60), At(120), At(180)], record.SpentSlots(repeating, At(420.9), TimeZoneInfo.Utc));
        Assert.Empty(record.SpentSlots(row, At(420)));
    }

    [Fact]
    public void CutOffLeavesThisProcessRunsAloneAndCanSettleByID()
    {
        var record = new RunRecord().Begin(Row(), App, Waiting, Noon, out _)
            .Begin(Row(), User, Started, Noon, out var started).Begin(Row(), App, Started, Noon, out var own)
            .Begin(Row(), App, Failed, Noon, out _);
        var cut = record.CutOff(new HashSet<Guid> { own });
        Assert.Equal([Missed, Unknown, Started, Failed], cut.Runs.Select(run => run.Result));
        Assert.Equal(cut, cut.CutOff(new HashSet<Guid> { own }));
        Assert.Equal([Missed, Ran, Started, Failed], cut.End(started, Ran).Runs.Select(run => run.Result));
        Assert.Equal([Waiting, Started, Started, Failed], record.Runs.Select(run => run.Result));
    }

    [Fact]
    public void FollowKeepsTheRootAndSharesTimesWithReopenedOccurrences()
    {
        var parent = Row();
        var child = Row("bbbb0002", due: 60);
        var grandchild = Row("cccc0003", due: 120);
        var record = new RunRecord().Follow(child.Id, parent.Id).Follow(grandchild.Id, child.Id)
            .Begin(grandchild, User, Ran, Noon, out var id);
        Assert.Equal(parent.Id, record.Series[child.Id]);
        Assert.Equal(parent.Id, record.Series[grandchild.Id]);
        var run = Assert.Single(record.Runs);
        Assert.Equal(grandchild.Id, run.Reminder);
        Assert.Equal(parent.Id, record.Root(run.Reminder));
        Assert.False(record.Blocks(parent));
        Assert.True(record.Blocks(Row(due: 120.6)));
        Assert.True(record.IsSpent(Row(child.Id, due: 120)));
        Assert.False(record.End(id, null).Blocks(grandchild));
    }

    [Fact]
    public void PruneKeepsASlotAheadOfASleepingRepeatAndOnlyDropsDeadLinks()
    {
        const int day = 86_400;
        var old = At(-32 * day);
        var parent = Row();
        var child = Row("bbbb0002", due: -32 * day);
        var sleeping = Row("cccc0003", due: -33 * day) with { Repeating = new(Repeat.Every("1d")) };
        var live = Row("dddd0004", due: -33 * day);
        var record = new RunRecord().Follow(child.Id, parent.Id).Follow(sleeping.Id, parent.Id).Follow(live.Id, parent.Id)
            .Follow("eeee0005", parent.Id).Begin(child, App, Ran, old, out var ahead).Begin(live, App, Ran, old, out var atDue)
            .Begin(Row(due: -33 * day), User, Ran, At(-31 * day), out var atCutoff)
            .Begin(Row(due: -33 * day, fire: 60), User, Ran, old, out var futureFire)
            .Begin(Row(due: -34 * day), App, Ran, old, out _).Prune([sleeping, live], Noon);
        Assert.Equal([ahead, atDue, atCutoff, futureFire], record.Runs.Select(run => run.Id));
        Assert.Equal([child.Id, sleeping.Id, live.Id], record.Series.Keys.Order());
        record = record.Prune([live], Noon);
        Assert.Equal([atDue, atCutoff, futureFire], record.Runs.Select(run => run.Id));
        Assert.Equal(live.Id, Assert.Single(record.Series).Key);
    }

    [Fact]
    public void CodingMatchesVersionOneAndRefusesDamagedEntries()
    {
        var record = new RunRecord().Begin(Row(due: 0.7), App, Started, At(1.2).ToOffset(TimeSpan.FromHours(3)), out _);
        var text = Json.Write(record.ToJson(), JsonStyle.Pretties);
        Assert.Equal(record, Decode(text));
        Assert.Contains("\"version\" : 1", text);
        Assert.Contains("2027-01-15T08:00:00Z", text);
        Assert.Contains("2027-01-15T08:00:01Z", text);
        Assert.Equal(Unknown, Decode(text.Replace("\"started\"", "\"unfamiliar\"", StringComparison.Ordinal)).Interruption(Row()));
        foreach (var (before, after) in new[]
        {
            ("\"started\"", "4"), ("\"app\"", "\"daemon\""), ("\"due\"", "\"other\""), ("\"version\" : 1", "\"version\" : -1"),
        })
            Assert.Throws<DecodeException>(() => Decode(text.Replace(before, after, StringComparison.Ordinal)));
        var json = record.ToJson();
        Json.Array(json["runs"]).Add(Json.Array(json["runs"])[0]!.DeepClone());
        Assert.Throws<DecodeException>(() => RunRecord.FromJson(json));
    }

    [Fact]
    public void DoubtWithoutTimesBlocksTheSeriesUntilALaterClick()
    {
        var record = Decode("""
            {"version":1,"series":{"bbbb0002":"aaaa0001"},"runs":[
              {"id":"00000000-0000-0000-0000-000000000001","reminder":"aaaa0001",
               "by":"app","at":"2027-01-15T08:00:00Z","result":"doubt"}]}
            """);
        var later = Row("bbbb0002", due: 60, fire: 120);
        Assert.True(record.Blocks(later));
        Assert.False(record.IsSpent(later));
        record = record.Begin(Row(), App, Ran, At(1), out _);
        Assert.True(record.Blocks(later));
        var clicked = record.Begin(Row(), User, Started, At(-1), out var click);
        Assert.True(clicked.Blocks(later));
        Assert.True(clicked.End(click, Doubt).Blocks(later));
        Assert.False(clicked.End(click, Ran).Blocks(later));
        Assert.True(clicked.Blocks(later, except: click));
        Assert.DoesNotContain(clicked.End(click, Ran).Prune([], At(32 * 86_400)).Runs, run => run.Due is null);
        record = clicked.End(click, null).Prune([], At(32 * 86_400));
        Assert.True(record.Blocks(Row(due: 60)));
        Assert.Null(Assert.Single(record.Runs).Fire);
    }

    [Fact]
    public void RecordOnlyWritesPreserveReminderBytesAndThrowingBodiesSaveNothing()
    {
        using var folder = new TestFolder();
        var path = folder.Write("{ \n  \"reminders\" : [] \n }\n", "made-up.store");
        var file = new ReminderStore(path, lockWait: TimeSpan.Zero);
        Assert.Equal(folder["made-up-runs.json"], file.RunRecordPath);
        foreach (var store in new[] { file, new ReminderStore(null) })
        {
            Assert.Throws<InvalidOperationException>(() => store.Mutate(data =>
            {
                data.Runs = data.Runs.Begin(Row(), User, Started, Noon, out _);
                throw new InvalidOperationException("Example");
            }));
            Assert.Empty(store.Load().Runs.Runs);
            if (store == file) Assert.False(File.Exists(file.RunRecordPath));
            store.Mutate(data => data.Runs = data.Runs.Begin(Row(), User, Started, Noon, out _));
            Assert.True(store.Load().Runs.Blocks(Row()));
        }
        var marked = File.ReadAllBytes(path);
        Assert.Equal(1, file.Load().RunRecordVersion);
        file.Mutate(data => data.Runs = data.Runs.Begin(Row(due: 60), User, Ran, Noon, out _));
        Assert.Equal(marked, File.ReadAllBytes(path));
        Assert.DoesNotContain("\"runs\"", System.Text.Encoding.UTF8.GetString(ReminderStore.Encode(file.Load())));
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(file.RunRecordPath!));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("{\"version\":1,\"runs\":[],\"series\":{}}")]
    [InlineData("{")]
    public void TheRecordIsWrittenFirstAndRolledBackIfTheListCannotBeSaved(string? previous)
    {
        using var folder = new TestFolder();
        var path = folder.Write(previous is null ? """{"reminders":[]}""" : """{"reminders":[],"runRecord":1}""", "made-up.store");
        var backup = folder["original.store"];
        var original = File.ReadAllBytes(path);
        var file = new ReminderStore(path, lockWait: TimeSpan.Zero);
        if (previous is not null) File.WriteAllText(file.RunRecordPath!, previous);
        file.BeforeReplacingReminders = () =>
        {
            Assert.True(RunRecord.FromJson(Json.Parse(File.ReadAllBytes(file.RunRecordPath!))).Blocks(Row()));
            File.Move(path, backup);
            folder.Write("Example", "made-up.store", "keeps-the-directory");
        };
        try
        {
            file.Mutate(data =>
            {
                data.Reminders = [Row()];
                data.Runs = data.Runs.Begin(Row(), User, Started, Noon, out _);
            });
            Assert.NotNull(file.Busy);
            Assert.Equal(original, File.ReadAllBytes(backup));
            Assert.Equal(previous, File.Exists(file.RunRecordPath) ? File.ReadAllText(file.RunRecordPath!) : null);
            Assert.Empty(Directory.GetFiles(folder.Path, "*.broken*.json"));
        }
        finally
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
            if (File.Exists(backup)) File.Move(backup, path);
        }
    }

    [Fact]
    public void AFailedPutBackIsBusyAndRetriedOnTheNextRead()
    {
        using var folder = new TestFolder();
        var path = folder["reminders.json"];
        var file = new ReminderStore(path, lockWait: TimeSpan.Zero);
        var row = Row();
        file.Mutate(data => data.Reminders = [row]);
        var previous = File.ReadAllBytes(file.RunRecordPath!);
        file.BeforeReplacingReminders = () =>
        {
            file.BeforeWritingRunRecord = () => throw new IOException("Example disk full");
            throw new IOException("Example reminders write failed");
        };
        file.Mutate(data =>
        {
            data.Reminders = [row with { Title = "Changed" }];
            data.Runs = data.Runs.Begin(row, User, Started, Noon, out _);
        });
        Assert.Null(file.Failure);
        Assert.Contains("could not restore", file.Busy);
        Assert.NotEqual(previous, File.ReadAllBytes(file.RunRecordPath!));
        file.BeforeWritingRunRecord = null;
        file.BeforeReplacingReminders = null;
        var saved = file.Load();
        Assert.Null(file.Busy);
        Assert.Equal(row, Assert.Single(saved.Reminders));
        Assert.Empty(saved.Runs.Runs);
        Assert.Equal(previous, File.ReadAllBytes(file.RunRecordPath!));
    }

    [Fact]
    public void ARecordCreatedDuringTheChangeIsLeftAlone()
    {
        using var folder = new TestFolder();
        var file = new ReminderStore(folder["made-up.store"], lockWait: TimeSpan.Zero);
        const string foreign = """{"reminders":[]}""";
        file.Mutate(data =>
        {
            File.WriteAllText(file.RunRecordPath!, foreign);
            data.Reminders = [Row()];
        });
        Assert.NotNull(file.Busy);
        Assert.Null(file.Failure);
        file.Load();
        Assert.NotNull(file.Failure);
        Assert.False(File.Exists(file.Path));
        Assert.Equal(foreign, File.ReadAllText(file.RunRecordPath!));
    }

    [Fact]
    public void ARecordLinkIsRefusedBeforeReadingIt()
    {
        if (OperatingSystem.IsWindows()) return;
        using var folder = new TestFolder();
        var file = new ReminderStore(folder["made-up.store"], lockWait: TimeSpan.Zero);
        var target = folder.Write("""{"version":1,"runs":[],"series":{}}""", "target.json");
        File.CreateSymbolicLink(file.RunRecordPath!, target);
        file.Mutate(data => data.Reminders = [Row()]);
        Assert.Contains("not a regular file", file.Failure);
        Assert.Equal(target, new FileInfo(file.RunRecordPath!).LinkTarget);
        Assert.False(File.Exists(file.Path));
    }

    [Fact]
    public void BusyRecordRefusesTheChangeAndCanBeRetried()
    {
        using var folder = new TestFolder();
        var file = new ReminderStore(folder["made-up.store"], lockWait: TimeSpan.Zero);
        file.Mutate(data => data.Runs = data.Runs.Begin(Row(), User, Started, Noon, out _));
        var original = File.ReadAllBytes(file.RunRecordPath!);
        using (File.Open(file.RunRecordPath!, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            file.Mutate(data => throw new InvalidOperationException("The callback must wait"));
            Assert.Contains("made-up-runs.json", file.Busy);
            Assert.Null(file.Failure);
        }
        file.Mutate(data => data.Reminders = [Row()]);
        Assert.Single(file.Load().Reminders);
        Assert.Equal(original, File.ReadAllBytes(file.RunRecordPath!));
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(false, true, true)]
    public void WindowsClaimsMoveOverOnce(bool started, bool oldName, bool unreadable)
    {
        using var folder = new TestFolder();
        var row = Row().Snoozed(At(60), Noon);
        var raw = new ReminderFile([row]).ToJson();
        if (!oldName) Json.Array(raw["reminders"])[0]!["lastRunFor"] = row.FireAt.Iso();
        var path = folder.Write(Json.Bytes(raw, JsonStyle.Pretties), "reminders.json");
        var token = Guid.NewGuid().ToString("D");
        var name = $"auto-reminders.json-{row.Id}-{row.DueAt.UtcTicks}" + (oldName ? "" : $"-{row.FireAt.UtcTicks}") + ".claim";
        var claim = folder.Write(token + (oldName ? "\nclosed-history" : ""), "runs", name);
        if (started) folder.Write("", "runs", token + ".started");
        var file = new ReminderStore(path, lockWait: TimeSpan.Zero);
        using (unreadable ? Files.Lock(claim, TimeSpan.Zero) : null)
            file.Mutate(data => data.Reminders = [row with { Title = "Changed" }]);

        var loaded = file.Load();
        Assert.Null(file.Failure);
        Assert.Equal(1, loaded.RunRecordVersion);
        Assert.Equal(row.FireAt, Assert.Single(loaded.Reminders).FireAt);
        var migrated = Assert.Single(loaded.Runs.Runs, run => run.Result is Started or Waiting);
        Assert.Equal(started || unreadable ? Started : Waiting, migrated.Result);
        Assert.Equal(oldName ? row.DueAt : row.FireAt, migrated.Fire);
        if (!oldName) Assert.Contains(loaded.Runs.Runs, run => run.Result == Ran && run.Fire == row.FireAt);
        if (!unreadable) Assert.False(File.Exists(claim));

        // A Windows sharing lock can leave a claim behind. A leftover has no effect once migration was saved.
        File.WriteAllText(claim, token);
        file.Mutate(data => data.Reminders = [row with { Title = "Changed again" }]);
        Assert.Equal(loaded.Runs, file.Load().Runs);
        Assert.True(File.Exists(claim));
        File.SetLastWriteTimeUtc(claim, Noon.AddDays(-8).UtcDateTime);
        file.RemoveOldClaims(Noon);
        Assert.False(File.Exists(claim));
    }

    [Fact]
    public void ClaimMigrationAndCleanupUseTheWholeStoreNameIgnoringCase()
    {
        using var folder = new TestFolder();
        var row = Row();
        var path = folder.Write(ReminderStore.Encode(new([row])), "reminders.json");
        var token = Guid.NewGuid().ToString("D");
        var otherToken = Guid.NewGuid().ToString("D");
        var claim = folder.Write(token, "runs", $"auto-Reminders.json-{row.Id}-{row.DueAt.UtcTicks}.claim");
        folder.Write("", "runs", token + ".started");
        var other = folder.Write(otherToken + "\nclosed-history", "runs", $"auto-reminders.json-work-{row.Id}-{row.DueAt.UtcTicks}.claim");
        var marker = folder.Write("", "runs", otherToken + ".started");
        var file = new ReminderStore(path);
        file.Mutate(data => data.Reminders = [row with { Title = "Migrated" }]);
        Assert.Equal(Started, Assert.Single(file.Load().Runs.Runs).Result);
        Assert.False(File.Exists(claim));

        File.WriteAllText(claim, token);
        var malformed = folder.Write(token, "runs", $"auto-reminders.json-{row.Id}-not-a-time.claim");
        foreach (var old in new[] { claim, other, marker, malformed }) File.SetLastWriteTimeUtc(old, Noon.AddDays(-8).UtcDateTime);
        file.RemoveOldClaims(Noon);
        TerminalLauncher.RemoveOldRuns(folder["runs"], Noon);
        Assert.False(File.Exists(claim));
        Assert.True(File.Exists(other));
        Assert.True(File.Exists(marker));
        Assert.True(File.Exists(malformed));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheCliCanChangeRemindersWhenAnAlreadyMigratedRecordIsLost(bool damaged)
    {
        using var folder = new TestFolder();
        var file = new ReminderStore(folder["reminders.json"]);
        var row = Row();
        file.Mutate(data => data.Reminders = [row]);
        if (damaged) File.WriteAllText(file.RunRecordPath!, "{");
        else File.Delete(file.RunRecordPath!);
        var cli = new ReminderStore(file.Path, repair: false);
        Assert.Equal(0, CLI.Run(["edit", row.Id, "--title", "CLI edit"], cli, folder.Env(), Noon).Status);
        Assert.Equal(damaged, File.Exists(file.RunRecordPath));
        if (damaged) Assert.Equal("{", File.ReadAllText(file.RunRecordPath!));
        Assert.Equal("CLI edit", Assert.Single(file.Load().Reminders).Title);
        file.Mutate(_ => { });
        Assert.Contains("Each automatic reminder waits for your click once", file.LostRuns);
        Assert.True(file.Load().Runs.BlockedByDoubt(row));
    }

    [Fact]
    public void TheCliLinksEverySuccessorToTheRoot()
    {
        using var folder = new TestFolder();
        var file = new ReminderStore(folder["made-up.store"], lockWait: TimeSpan.Zero);
        var parent = Row() with { Repeating = new(Repeat.Every("1h")) };
        file.Mutate(data =>
        {
            data.Reminders = [parent];
            data.Runs = data.Runs.Begin(Row(due: 7200), User, Ran, Noon, out _);
        });
        Assert.Equal(0, CLI.Run(["done", parent.Id], file, folder.Env(), Noon, calendar: TimeZoneInfo.Utc).Status);
        var child = Assert.Single(file.Load().Reminders, r => r.Status == ReminderStatus.Scheduled);
        Assert.Equal(0, CLI.Run(["done", child.Id], file, folder.Env(), At(3600), calendar: TimeZoneInfo.Utc).Status);
        var saved = file.Load();
        var grandchild = Assert.Single(saved.Reminders, r => r.Status == ReminderStatus.Scheduled);
        Assert.Equal(parent.Id, saved.Runs.Series[child.Id]);
        Assert.Equal(parent.Id, saved.Runs.Series[grandchild.Id]);
        Assert.True(saved.Runs.Blocks(grandchild));
    }
}
