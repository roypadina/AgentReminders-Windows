namespace AgentReminders;

public sealed partial class CLITests
{
    private static readonly LaunchSettings PhoneReady = new() { NtfyTopic = "reminders" };

    [Fact]
    public void PushOnOffAndJSON()
    {
        appRunning = true;
        var added = Run(["add", "--title", "Soak", "--in", "1h", "--push", "on", "--json"], PhoneReady);
        Assert.Equal(0, added.Status);
        var json = Object(added.Output);
        Assert.True(Flag(json, "push"));
        Assert.True(Flag(json, "sends_to_phone"));
        Assert.Null(json["warning"]);
        var id = Get(json, "id");
        Assert.True(store.Load().Reminders[0].Push);
        Assert.Equal(0, Run(["edit", id, "--push", "off", "--json"], PhoneReady).Status);
        Assert.False(store.Load().Reminders[0].Push);
        var shown = Object(Run(["show", id, "--json"], PhoneReady).Output);
        Assert.False(Flag(shown, "push"));
        Assert.False(Flag(shown, "sends_to_phone"));
        Assert.Contains("\nphone: off (not sent)", Run(["show", id], PhoneReady).Output);
        var listed = Json.Array(Json.Parse(Run(["list", "--json"], PhoneReady).Output));
        Assert.False(Json.Flag(Assert.Single(listed).At("push")));
        var plain = Object(Run(["add", "--title", "Plain", "--in", "1h", "--json"], PhoneReady).Output);
        Assert.False(Flag(plain, "push"));
        Assert.False(Flag(plain, "sends_to_phone"));
        Assert.Contains("\nphone: off (not sent)", Run(["show", Get(plain, "id")], PhoneReady).Output);
    }

    [Fact]
    public void PushWarnsWhenThePhoneIsNotSetUpAndRefusesOtherValues()
    {
        var added = Run("add", "--title", "Soak", "--in", "1h", "--push", "on");
        Assert.Equal(0, added.Status);
        Assert.Contains(CLI.PhoneOffWarning, added.Output);
        var json = Object(Run("add", "--title", "Soak", "--in", "1h", "--push", "on", "--json").Output);
        Assert.Equal($"{CLI.NotRunningWarning} {CLI.PhoneOffWarning}", Get(json, "warning"));
        Assert.DoesNotContain(CLI.PhoneOffWarning, Run("add", "--title", "Off", "--in", "1h", "--push", "off").Output);
        var bad = Run("add", "--title", "x", "--in", "1h", "--push", "yes");
        Assert.Equal(2, bad.Status);
        Assert.Contains("--push takes on or off, not 'yes'", bad.Error);
        foreach (var option in new[] { "--server", "--topic", "--token" })
            Assert.Equal(2, Run("add", "--title", "x", "--in", "1h", option, "x").Status);
    }
}
