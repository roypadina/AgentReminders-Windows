namespace AgentReminders.Tests;

public sealed class FolderWatchTests
{
    [Fact]
    public void ExternalWriteIsReadBeforeAClockTick()
    {
        using var folder = new TestFolder();
        MainThread.Run(async () =>
        {
            var clock = new Clock();
            var fakes = new ModelFakes();
            var path = folder["reminders.json"];
            var cli = new ReminderStore(path);
            var r = new Reminder("acbd0001", "Made-up reminder", clock.Now.Plus(3600), clock.Now, "user");
            cli.Mutate(data => data.Reminders = [r]);
            // FSEvents can deliver the fixture setup alongside the first watched write.
            if (!OperatingSystem.IsWindows()) await Task.Delay(500);
            using var store = fakes.Store(new(path), clock);
            store.Start();
            await Task.Delay(OperatingSystem.IsWindows() ? 50 : 700);
            var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            store.Changed += () =>
            {
                if (store.Reminder(r.Id)?.Status == ReminderStatus.Done) changed.TrySetResult();
            };
            cli.Mutate(data => data.Reminders = [data.Reminders[0].Closed(ReminderStatus.Done, "cli", clock.Now)]);
            await changed.Task.WaitAsync(TimeSpan.FromSeconds(OperatingSystem.IsWindows() ? 8 : 30));
            Assert.Equal(ReminderStatus.Done, store.Reminder(r.Id)!.Status);
        }, TimeSpan.FromSeconds(OperatingSystem.IsWindows() ? 10 : 40));  // file events of a Mac can take their time
    }
}
