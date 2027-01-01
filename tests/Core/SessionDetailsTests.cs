using static AgentReminders.ReminderTestSupport;

namespace AgentReminders.Tests;

// NameAndSubjectAreRequiredInsideAnAgent, OptionalOutsideAnAgent, RemindOnlyRecordsTheSessionAndTheFolder,
// CodexThreadAndSessionIDOverride and EditChangesNameAndSubject require the CLI.
public sealed class SessionDetailsTests
{
    [Fact]
    public void OldAndHostileFilesDecode()
    {
        var old = ReadReminder("""{"id":"aaaa0001","title":"t","dueAt":"2027-01-15T09:00:00Z"}""");
        Assert.Null(old.SessionName);
        Assert.Null(old.Subject);
        Assert.Null(old.OriginSessionID);
        Assert.Null(old.OriginCwd);
        Assert.Null(old.OriginAgent);

        var hostile = ReadReminder("""
            {"id":"aaaa0001","title":"t","dueAt":"2027-01-15T09:00:00Z","sessionName":"a\u0007b​c","subject":42,
             "originSessionID":"--evil","originCwd":"relative/path","originAgent":"gemini"}
            """);
        Assert.Equal("a bc", hostile.SessionName);
        Assert.Null(hostile.Subject);
        Assert.Null(hostile.OriginSessionID);
        Assert.Null(hostile.OriginCwd);
        Assert.Null(hostile.OriginAgent);

        using var folder = new TestFolder();
        var r = Sample() with
        {
            SessionName = "n", Subject = "s", OriginSessionID = SessionB, OriginCwd = "/sample/project", OriginAgent = AgentKind.Codex,
        };
        Assert.Equal(r, RoundTrip(r));
        r = r with { OriginCwd = folder.Path };
        Assert.Equal(r, RoundTrip(r));
    }
}
