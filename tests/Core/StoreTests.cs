using static AgentReminders.ReminderTestSupport;
using static AgentReminders.TestSupport;

namespace AgentReminders.Tests;

public sealed class StoreTests
{
    [Fact]
    public void RoundTrip()
    {
        using var dir = new TestFolder();
        var path = dir["Agent Reminders", "reminders.json"];
        var store = new ReminderStore(path);
        Assert.Equal(new ReminderFile(), store.Load());
        var r = Sample(action: ReminderAction.Resume, cwd: dir.Path) with
        {
            Notes = "two\nlines", Prompt = "Verbatim \"$(rm -rf ~)\" `x`\n", SnoozedUntil = T0.Plus(60),
        };
        Add(store, r);
        Assert.Equal(r, Assert.Single(new ReminderStore(path).Load().Reminders));
        var json = File.ReadAllText(path);
        Assert.Contains("\"version\" : 1", json, StringComparison.Ordinal);
        Assert.Contains("\"dueAt\" : \"2027-01-15T09:00:00Z\"", json, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("")]
    [InlineData(""","ranTimes":["bad date",null,"2027-01-15T09:00:00Z",42]""")]
    public void MovesLegacyRunTimesOutOfTheReminderOnSave(string history)
    {
        using var dir = new TestFolder();
        const string before = """{"version":1,"reminders":[{"id":"abcd0001","title":"Example","dueAt":"2027-01-15T10:00:00Z" """;
        var path = dir.Write(before + history + "}]}", "reminders.json");
        var store = new ReminderStore(path, repair: false);
        store.Mutate(file => file.Reminders = [Assert.Single(file.Reminders) with { Title = "Edited" }]);
        Assert.Null(store.Failure);
        var row = Assert.Single(store.Load().Reminders);
        Assert.Equal("Edited", row.Title);
        Assert.DoesNotContain("ranTimes", dir.Text("reminders.json"), StringComparison.Ordinal);
        var entries = store.Load().Runs.Runs;
        if (history.Length == 0) Assert.Empty(entries);
        else Assert.Equal(RunRecord.Result.Doubt, Assert.Single(entries).Result); // A damaged legacy list is uncertain.
    }

    [Fact]
    public void OwnerOnlyPermissions()
    {
        // Unix permission bits apply only on Unix. Windows inherits the user's data folder permissions.
        if (OperatingSystem.IsWindows()) return;
        using var dir = new TestFolder();
        var path = dir["Agent Reminders", "reminders.json"];
        Add(new(path), Sample());
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(Path.GetDirectoryName(path)!));
    }

    [Fact]
    public void WritesOnlyWhenChanged()
    {
        using var dir = new TestFolder();
        var path = dir["reminders.json"];
        var store = new ReminderStore(path);
        Add(store, Sample());
        File.SetLastWriteTimeUtc(path, T0.Plus(-86_400).UtcDateTime);
        var before = File.GetLastWriteTimeUtc(path);
        store.Mutate(_ => { });
        Assert.Equal(before, File.GetLastWriteTimeUtc(path));
    }

    [Fact]
    public void ThrowingBodySavesNothing()
    {
        using var dir = new TestFolder();
        var store = new ReminderStore(dir["reminders.json"]);
        Add(store, Sample("aaaa0001"));
        Assert.Throws<Stop>(() => store.Mutate(file =>
        {
            file.Reminders = file.Reminders.Add(Sample("aaaa0002"));
            throw new Stop();
        }));
        Assert.Equal("aaaa0001", Assert.Single(store.Load().Reminders).Id);
    }

    private sealed class Stop : Exception;

    [Fact]
    public async Task TwoStoresOnOneFileLoseNothing()
    {
        using var dir = new TestFolder();
        var path = dir["reminders.json"];
        var a = new ReminderStore(path);
        var b = new ReminderStore(path);
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        async Task Write(ReminderStore store, int index)
        {
            await start.Task;
            for (var i = index; i < index + 100; i++) Add(store, Sample(FormattableString.Invariant($"bbbb{i:0000}")));
        }

        var first = Write(a, 0);
        var second = Write(b, 100);
        start.SetResult();
        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(45));

        var file = a.Load();
        Assert.Null(a.Failure);
        Assert.Null(b.Failure);
        Assert.Null(a.Busy);
        Assert.Null(b.Busy);
        Assert.Equal(200, file.Reminders.Count);
        Assert.Equal(Enumerable.Range(0, 200).Select(i => FormattableString.Invariant($"bbbb{i:0000}")),
            file.Reminders.Select(x => x.Id).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void UnreadableFileWithoutRepairIsLeftAlone()
    {
        using var dir = new TestFolder();
        var path = dir.Write("not json", "reminders.json");
        var cli = new ReminderStore(path, repair: false);
        Assert.Equal(new ReminderFile(), cli.Load());
        Add(cli, Sample());
        Assert.NotNull(cli.Failure);
        Assert.Equal("not json", File.ReadAllText(path));
    }

    [Fact]
    public void RepairKeepsEveryBrokenCopy()
    {
        using var dir = new TestFolder();
        var path = dir["reminders.json"];
        var app = new ReminderStore(path);
        for (var i = 0; i < 3; i++)
        {
            File.WriteAllText(path, $"bad file {i}");
            Assert.Equal(new ReminderFile(), app.Load());
            Assert.True(app.Repaired);
            Assert.Null(app.Failure);
            Assert.NotNull(app.RepairedName);
            Assert.Contains(app.RepairedName, app.RepairMessage);
            Assert.Equal($"bad file {i}", dir.Text(app.RepairedName));
        }
        Assert.Equal("bad file 0", dir.Text("reminders.broken.json"));
        Assert.Equal(new[] { "bad file 0", "bad file 1", "bad file 2" },
            Directory.GetFiles(dir.Path, "reminders.broken*.json").Select(File.ReadAllText).Order(StringComparer.Ordinal));
        Add(app, Sample());
        Assert.Single(new ReminderStore(path).Load().Reminders);
    }

    [Theory]
    [InlineData("""{"version":2,"future":1e400}""")]
    [InlineData("""{"future":[1e400,{"version":1}],"version":2.0}""")]
    [InlineData("""{"version":2,"reminders":[""")]
    public void NewerVersionIsCheckedBeforeDecodingOtherFields(string json)
    {
        using var dir = new TestFolder();
        var path = dir.Write(json, "reminders.json");
        var app = new ReminderStore(path);
        Assert.Empty(app.Load().Reminders);
        Assert.Contains("newer version", app.Failure);
        Assert.False(app.Repaired);
        Assert.Equal(json, File.ReadAllText(path));
        Assert.Empty(Directory.GetFiles(dir.Path, "*.broken*.json"));
    }

    [Fact]
    public void MissingKeysTakeDefaults()
    {
        using var dir = new TestFolder();
        var path = dir.Write("{}", "reminders.json");
        Assert.Equal(new ReminderFile(), new ReminderStore(path, repair: false).Load());
        dir.Write("""{"reminders":[{"id":"aaaa0001","title":"Old","dueAt":"2027-01-15T09:00:00Z"}]}""", "reminders.json");
        var cli = new ReminderStore(path, repair: false);
        var r = Assert.Single(cli.Load().Reminders);
        Assert.Null(cli.Failure);
        Assert.Equal(["aaaa0001", "Old", "", "", "", "cli"], new[] { r.Id, r.Title, r.Notes, r.ClosedBy, r.Prompt, r.CreatedBy });
        Assert.Equal(ReminderStatus.Scheduled, r.Status);
        Assert.Equal(ReminderAction.Remind, r.Action);
        Assert.Equal(AgentKind.Claude, r.Agent);
        Assert.Equal(r.DueAt, r.CreatedAt);
        Assert.False(r.CloseWhenDone);
        Assert.Null(r.SessionID ?? r.Cwd ?? r.LaunchedSessionID);
        Assert.Null(r.SnoozedUntil ?? r.ClosedAt ?? r.LaunchedAt);
        dir.Write("""{"version":1,"reminders":[{"title":"No id","dueAt":"2027-01-15T09:00:00Z"}]}""", "reminders.json");
        Assert.Equal(new ReminderFile(), new ReminderStore(path, repair: false).Load());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NewerVersionIsRefusedNotRepaired(bool repair)
    {
        using var dir = new TestFolder();
        const string newer = """{"version":2,"reminders":[{"id":"aaaa0001","kind":"future","action":"teleport"}]}""";
        var path = dir.Write(newer, "reminders.json");
        var store = new ReminderStore(path, repair);
        Assert.Equal(new ReminderFile(), store.Load());
        Add(store, Sample());
        Assert.False(store.Repaired);
        Assert.Contains("newer version of Agent Reminders (file version 2)", store.Failure, StringComparison.Ordinal);
        Assert.Equal(newer, File.ReadAllText(path));
        Assert.False(dir.Has("reminders.broken.json"));
        var failure = store.Failure;
        dir.Write("{}", "reminders.json");
        Assert.Equal(new ReminderFile(), store.Load());
        Assert.Equal(failure, store.Failure);
        Assert.Null(store.Busy);
    }

    [Fact]
    public void ReadErrorIsNotEmpty()
    {
        using var dir = new TestFolder();
        var path = dir.Folder("reminders.json");
        var app = new ReminderStore(path);
        Assert.Equal(new ReminderFile(), app.Load());
        Add(app, Sample());
        Assert.False(app.Repaired);
        Assert.Contains("could not be read", app.Failure, StringComparison.Ordinal);
        Assert.True(Directory.Exists(path));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EmptyFileIsEmpty(bool repair)
    {
        using var dir = new TestFolder();
        var store = new ReminderStore(dir.Write("", "reminders.json"), repair);
        Assert.Equal(new ReminderFile(), store.Load());
        Assert.Null(store.Failure);
        Assert.False(store.Repaired);
        Add(store, Sample());
        Assert.Single(new ReminderStore(store.Path).Load().Reminders);
    }

    [Fact]
    public void MemoryStoreAndRunsDirectory()
    {
        using var dir = new TestFolder();
        var memory = new ReminderStore(null);
        Add(memory, Sample());
        Assert.Single(memory.Load().Reminders);
        Assert.Null(memory.RunsDirectory);
        Assert.Null(memory.Busy);
        Assert.Equal(dir["unmade", "runs"], new ReminderStore(dir["unmade", "reminders.json"]).RunsDirectory);
        Assert.False(Directory.Exists(dir["unmade"]));
    }

    [Fact]
    public void HeldLockKeepsTheLastRead()
    {
        using var dir = new TestFolder();
        var path = dir["reminders.json"];
        var writer = new ReminderStore(path);
        Add(writer, Sample());
        var reader = new ReminderStore(path, lockWait: TimeSpan.Zero);
        var before = reader.Load();
        Assert.Single(before.Reminders);
        using (Files.Lock(dir["reminders.lock"], TimeSpan.Zero))
        {
            Assert.Equal(before, reader.Load());
            Assert.Contains("reminders.lock", reader.Busy, StringComparison.Ordinal);
            Assert.Null(reader.Failure);
        }
        Assert.Equal(before, reader.Load());
        Assert.Null(reader.Busy);
    }

    [Fact]
    public void HeldLockSkipsMutationAndLeavesFileUntouched()
    {
        using var dir = new TestFolder();
        // Reading to repair this file without the lock would move it.
        var path = dir.Write("not json", "reminders.json");
        var store = new ReminderStore(path, lockWait: TimeSpan.Zero);
        using (Files.Lock(dir["reminders.lock"], TimeSpan.Zero))
        {
            var called = false;
            var result = store.Mutate(file =>
            {
                called = true;
                file.Reminders = [Sample()];
                return 3;
            });
            Assert.Equal(default, result);
            Assert.False(called);
            Assert.Contains("reminders.lock", store.Busy, StringComparison.Ordinal);
            Assert.Null(store.Failure);
            Assert.False(store.Repaired);
            Assert.Equal("not json", dir.Text("reminders.json"));
            Assert.False(dir.Has("reminders.broken.json"));
        }
        Add(store, Sample());
        Assert.Null(store.Busy);
        Assert.Null(store.Failure);
        Assert.True(store.Repaired);
        Assert.Single(store.Load().Reminders);
    }

    [Fact]
    public void BusyDataFileKeepsTheLastReadAndSkipsMutation()
    {
        using var dir = new TestFolder();
        var path = dir["reminders.json"];
        var store = new ReminderStore(path);
        Add(store, Sample());
        var before = store.Load();
        using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Equal(before, store.Load());
            Assert.Contains("could not be read", store.Busy, StringComparison.Ordinal);
            Assert.Null(store.Failure);
            var result = store.Mutate(_ => "callback ran");
            Assert.Null(result);
            Assert.Contains("could not be read", store.Busy, StringComparison.Ordinal);
            Assert.Null(store.Failure);
        }
        Assert.Equal(before, store.Load());
        Assert.Null(store.Busy);
    }

    [Fact]
    public void AFolderItMayNotWriteToIsSaidAtOnceAndCanStillBeRead()
    {
        using var dir = new TestFolder();
        var folder = dir.Folder("data");
        var store = new ReminderStore(Path.Combine(folder, "reminders.json"));
        Add(store, Sample());
        (string Output, string Error, int Status) Run(params string[] args) =>
            CLI.Run(args, store, dir.Env(), TestSupport.T0, currentDirectory: folder, calendar: TimeZoneInfo.Utc);
        using (TestSupport.NoWriting(folder))
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var refused = Run("dismiss", Sample().Id);
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(3), $"took {clock.Elapsed}");
            Assert.Equal(1, refused.Status);
            Assert.Contains("access denied", refused.Error, StringComparison.Ordinal);
            Assert.Contains(folder, refused.Error, StringComparison.Ordinal);
            Assert.Contains("ask the user", refused.Error, StringComparison.Ordinal);
            Assert.DoesNotContain("busy", refused.Error, StringComparison.Ordinal);
            var shown = Run("show", Sample().Id);
            Assert.Equal((0, ""), (shown.Status, shown.Error));
            Assert.Null(store.Failure);
        }
        Assert.Equal(0, Run("dismiss", Sample().Id).Status);
        Assert.Null(store.Denied);
    }

    public static bool IsWindows => OperatingSystem.IsWindows();

    [Fact(Skip = "Only Windows says access denied for a short time", SkipUnless = nameof(IsWindows))]
    public async Task AShortAccessDeniedOnTheLockIsTriedAgain()
    {
        using var dir = new TestFolder();
        var path = dir.Write("", "reminders.lock");
        File.SetAttributes(path, FileAttributes.ReadOnly);
        var free = Task.Run(async () =>
        {
            await Task.Delay(300);
            File.SetAttributes(path, FileAttributes.Normal);
        }, TestContext.Current.CancellationToken);
        using var held = Files.TryLock(path, TimeSpan.FromSeconds(10));
        Assert.NotNull(held);
        await free;
    }

    [Fact]
    public void SaveFailureIsBusyAndRetryWorks()
    {
        using var dir = new TestFolder();
        var path = dir["reminders.json"];
        var store = new ReminderStore(path);
        var result = store.Mutate(file =>
        {
            // The absent file read as empty. A directory now blocks the atomic replacement.
            Directory.CreateDirectory(path);
            file.Reminders = [Sample()];
            return "callback ran";
        });
        Assert.Equal("callback ran", result);
        Assert.Contains("could not save", store.Busy, StringComparison.Ordinal);
        Assert.Null(store.Failure);
        Assert.Empty(Directory.EnumerateFileSystemEntries(path));
        Directory.Delete(path);
        Add(store, Sample());
        Assert.Null(store.Busy);
        Assert.Null(store.Failure);
        Assert.Equal(Sample(), Assert.Single(store.Load().Reminders));
    }

    private static void Add(ReminderStore store, Reminder r) => store.Mutate(file => { file.Reminders = file.Reminders.Add(r); });
}
