using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace AgentReminders;

/// <summary>The only stored state. Due, upcoming and snoozed are derived from the clock.</summary>
internal enum ReminderStatus { Scheduled, Done, Dismissed, Expired }
internal enum ReminderAction { Remind, Resume, New, Command }
internal enum ReminderState { Due, Upcoming, Snoozed, Done, Dismissed, Expired }

/// <summary>Text an agent wrote is data. Title and notes are cleaned. The prompt stays verbatim.</summary>
internal sealed partial record Reminder(string Id, string Title, DateTimeOffset DueAt, DateTimeOffset CreatedAt, string CreatedBy)
{
    internal const int TitleMax = 120, NotesMax = 2_000, SessionNameMax = 80, SubjectMax = 160, OriginCwdMax = 1_024,
        PromptMaxBytes = 32 * 1024, ByMax = 64, CommandMaxBytes = 8 * 1024, MaxLateRules = 10, AgentNoteMax = 160;
    internal const int MaxScheduled = 500;
    internal const double KeepClosed = 30 * 86_400, OverdueAfter = 60;

    internal string Notes { get; init; } = "";
    internal DateTimeOffset? SnoozedUntil { get; init; }
    internal ReminderStatus Status { get; init; } = ReminderStatus.Scheduled;
    internal DateTimeOffset? ClosedAt { get; init; }
    internal string ClosedBy { get; init; } = "";
    internal ReminderAction Action { get; init; } = ReminderAction.Remind;
    internal AgentKind Agent { get; init; } = AgentKind.Claude;
    internal string? SessionID { get; init; }
    internal string? Cwd { get; init; }
    internal string Prompt { get; init; } = "";
    internal bool CloseWhenDone { get; init; }
    internal DateTimeOffset? LaunchedAt { get; init; }
    internal string? LaunchedSessionID { get; init; }
    internal string? ConfigDir { get; init; }
    internal string Command { get; init; } = "";
    internal bool Auto { get; init; }
    /// <summary>One handling per fire. Lateness at handling picks the late rule.</summary>
    internal DateTimeOffset? HandledAt { get; init; }
    internal ValueList<LateRule> LateRules { get; init; } = [];
    internal DateTimeOffset? LastRunAt { get; init; }
    /// <summary>The fire time that already had a run, including a run started early.</summary>
    internal DateTimeOffset? LastRunFor { get; init; }
    /// <summary>Other planned times that already had their run. Only a click runs them again.</summary>
    internal ValueList<DateTimeOffset> RanTimes { get; init; } = [];
    internal long? ExitStatus { get; init; }
    internal bool? Push { get; init; }
    // The creating session's details and agent marks are for display only.
    internal string? SessionName { get; init; }
    internal string? Subject { get; init; }
    internal string? OriginSessionID { get; init; }
    internal string? OriginCwd { get; init; }
    internal AgentKind? OriginAgent { get; init; }
    internal DateTimeOffset? AutomaticRunAt { get; init; }
    internal DateTimeOffset? SeenAt { get; init; }
    internal DateTimeOffset? AgentDoneAt { get; init; }
    internal string? AgentBy { get; init; }
    internal string? AgentNote { get; init; }
    /// <summary>Done or expired passes the repeat on to a successor, so reopening cannot fork the series.</summary>
    internal Repeat? Repeating { get; init; }

    internal static Reminder FromJson(JsonNode? json)
    {
        var o = Json.Object(json);
        var id = o.Need("id", Json.Text);
        var title = CleanTitle(o.Need("title", Json.Text));
        var due = o.Need("dueAt", Json.IsoDate);
        var originID = o.Try("originSessionID", Json.Text);
        var originCwd = o.Try("originCwd", Json.Text);
        string? Origin(string key, int max) => o.Try(key, Json.Text) is { } text ? CleanOrigin(text, max) : null;

        return new(id, title, due, o.Read("createdAt", Json.IsoDate) ?? due,
            PromptTemplate.Clean(o.Read("createdBy", Json.Text) ?? "cli", ByMax))
        {
            Notes = CleanNotes(o.Read("notes", Json.Text) ?? ""),
            SnoozedUntil = o.Read("snoozedUntil", Json.IsoDate),
            Status = o.Read("status", Json.Word<ReminderStatus>) ?? ReminderStatus.Scheduled,
            ClosedAt = o.Read("closedAt", Json.IsoDate),
            ClosedBy = PromptTemplate.Clean(o.Read("closedBy", Json.Text) ?? "", ByMax),
            Action = o.Read("action", Json.Word<ReminderAction>) ?? ReminderAction.Remind,
            Agent = o.Read("agent", Json.Word<AgentKind>) ?? AgentKind.Claude,
            SessionID = o.Read("sessionID", Json.Text),
            Cwd = o.Read("cwd", Json.Text),
            Prompt = o.Read("prompt", Json.Text) ?? "",
            CloseWhenDone = o.Read("closeWhenDone", Json.Flag) ?? false,
            LaunchedAt = o.Read("launchedAt", Json.IsoDate),
            LaunchedSessionID = o.Read("launchedSessionID", Json.Text),
            ConfigDir = o.Read("configDir", Json.Text),
            Command = o.Read("command", Json.Text) ?? "",
            Auto = o.Read("auto", Json.Flag) ?? false,
            HandledAt = o.Read("handledAt", Json.IsoDate),
            LateRules = o.Read("lateRules", x => Json.List(x, AgentReminders.LateRule.FromJson)) ?? [],
            LastRunAt = o.Read("lastRunAt", Json.IsoDate),
            LastRunFor = o.Read("lastRunFor", Json.IsoDate),
            RanTimes = o["ranTimes"] is JsonArray times
                ? Ahead(times.Select(date => Dates.ParseIso(Json.AsText(date))).OfType<DateTimeOffset>(), after: null)
                : [],
            ExitStatus = o.Read("exitStatus", Json.Long),
            Push = o.Read("push", Json.Flag),
            // A bad display-only value or repeat is dropped without dropping the reminder.
            SessionName = Origin("sessionName", SessionNameMax),
            Subject = Origin("subject", SubjectMax),
            OriginSessionID = originID is not null && LaunchPlanner.IsValidSessionID(originID) ? originID : null,
            OriginCwd = originCwd is not null && (originCwd.StartsWith('/') || Paths.IsAbsolute(originCwd)) ? CleanOrigin(originCwd, OriginCwdMax) : null,
            OriginAgent = o.Try("originAgent", Json.Word<AgentKind>),
            AutomaticRunAt = o.Try("automaticRunAt", Json.IsoDate),
            SeenAt = o.Try("seenAt", Json.IsoDate),
            AgentDoneAt = o.Try("agentDoneAt", Json.IsoDate),
            AgentBy = Origin("agentBy", ByMax),
            AgentNote = Origin("agentNote", AgentNoteMax),
            Repeating = o.Try("repeating", Repeat.FromJson),
        };
    }

    internal JsonObject ToJson() => Json.Object(
        ("id", Id), ("title", Title), ("notes", Notes), ("dueAt", DueAt.Iso()), ("snoozedUntil", SnoozedUntil?.Iso()),
        ("status", Status.Raw()), ("closedAt", ClosedAt?.Iso()), ("closedBy", ClosedBy), ("action", Action.Raw()),
        ("agent", Agent.Raw()), ("sessionID", SessionID), ("cwd", Cwd), ("prompt", Prompt), ("closeWhenDone", CloseWhenDone),
        ("createdAt", CreatedAt.Iso()), ("createdBy", CreatedBy), ("launchedAt", LaunchedAt?.Iso()), ("launchedSessionID", LaunchedSessionID),
        ("configDir", ConfigDir), ("command", Command), ("auto", Auto), ("handledAt", HandledAt?.Iso()),
        ("lateRules", Json.Array(LateRules.Select(x => x.ToJson()))), ("lastRunAt", LastRunAt?.Iso()), ("lastRunFor", LastRunFor?.Iso()), ("exitStatus", ExitStatus),
        ("ranTimes", RanTimes.Count == 0 ? null : Json.Array(RanTimes.Select(time => time.Iso()))),
        ("push", Push), ("sessionName", SessionName), ("subject", Subject), ("originSessionID", OriginSessionID),
        ("originCwd", OriginCwd), ("originAgent", OriginAgent?.Raw()), ("automaticRunAt", AutomaticRunAt?.Iso()),
        ("seenAt", SeenAt?.Iso()), ("agentDoneAt", AgentDoneAt?.Iso()), ("agentBy", AgentBy), ("agentNote", AgentNote),
        ("repeating", Repeating?.ToJson()));

    internal static string? CleanOrigin(string text, int max) => PromptTemplate.Clean(text, max) is { Length: > 0 } cleaned ? cleaned : null;

    internal DateTimeOffset FireAt => SnoozedUntil ?? DueAt;
    internal ReminderState State(DateTimeOffset now) => Status switch
    {
        ReminderStatus.Done => ReminderState.Done,
        ReminderStatus.Dismissed => ReminderState.Dismissed,
        ReminderStatus.Expired => ReminderState.Expired,
        _ => FireAt <= now ? ReminderState.Due : SnoozedUntil is null ? ReminderState.Upcoming : ReminderState.Snoozed,
    };
    internal bool IsOverdue(DateTimeOffset now) => State(now) == ReminderState.Due && now.Since(FireAt) > OverdueAfter;

    internal static string NewID(IReadOnlySet<string> existing)
    {
        string id;
        do { id = Guid.NewGuid().ToString("N")[..8]; } while (existing.Contains(id));
        return id;
    }

    internal static string CleanTitle(string text) => PromptTemplate.Clean(text, TitleMax);
    internal static string CleanNotes(string text)
    {
        // Swift's split on LF leaves CRLF intact, since CRLF is one character.
        var lines = LineFeed().Split(text).Select(line => PromptTemplate.Clean(line, NotesMax));
        return Text.Prefix(Text.Trim(string.Join('\n', lines)), NotesMax);
    }

    private static readonly ValueSet<string> ReservedBy = ["user", "launch", "cli", "rule"];

    internal static string CleanBy(string text, string fallback = "cli")
    {
        var by = PromptTemplate.Clean(text, ByMax);
        return by.Length == 0 || ReservedBy.Contains(by.ToLowerInvariant()) ? fallback : by;
    }

    internal enum Field { Title, Notes, When, Session, Folder, Prompt, Command, Auto, Late }
    internal static string? CommandProblem(string text)
    {
        if (Text.IsBlank(text)) return "The command is empty";
        if (Encoding.UTF8.GetByteCount(text) > CommandMaxBytes) return "The command is longer than 8 KB";
        if (text.Contains('\0')) return "The command contains a NUL character";
        // Carriage returns, escape sequences and format marks can disguise what actually runs.
        foreach (var rune in text.EnumerateRunes())
            if (rune.Value is not ('\n' or '\t') && Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format)
                return "The command contains a control or invisible formatting character";
        return null;
    }

    internal static string? PromptProblem(string text)
    {
        if (Text.IsBlank(text)) return "The prompt is empty";
        return Encoding.UTF8.GetByteCount(text) > PromptMaxBytes ? "The prompt is longer than 32 KB" : null;
    }

    internal ValueList<(Field Field, string Message)> Problems(DateTimeOffset? now = null, string? home = null, bool checkUnusedFolder = true,
        Func<string, bool>? folderExists = null)
    {
        var found = new List<(Field, string)>();
        if (Text.TrimSpaces(Title).Length == 0) found.Add((Field.Title, "The title is empty"));
        if (Text.Count(Title) > TitleMax) found.Add((Field.Title, $"The title is longer than {TitleMax} characters"));
        if (Text.Count(Notes) > NotesMax) found.Add((Field.Notes, $"The notes are longer than {NotesMax} characters"));
        if (DueAt <= now) found.Add((Field.When, "The time is in the past"));
        if (Action == ReminderAction.Resume && !LaunchPlanner.IsValidSessionID(SessionID ?? ""))
            found.Add((Field.Session, string.IsNullOrEmpty(SessionID) ? "A session id is needed to resume a session" : LaunchError.BadSessionID().Message));
        if (Action != ReminderAction.Remind || (checkUnusedFolder && Cwd is not null) || LateRules.Any(x => x.Then == AgentReminders.LateRule.Kind.Command))
        {
            if (string.IsNullOrEmpty(Cwd)) found.Add((Field.Folder, "A folder is needed to start the session in"));
            else
            {
                try
                {
                    LaunchPlanner.Directory(Cwd, home ?? Paths.Home(Paths.Environment), folderExists);
                }
                catch (LaunchError) { found.Add((Field.Folder, LaunchError.BadWorkingDirectory(Cwd).Message)); }
            }
        }
        if (Action is ReminderAction.Resume or ReminderAction.New)
        {
            if (PromptProblem(Prompt) is { } problem) found.Add((Field.Prompt, problem));
        }
        else if (Encoding.UTF8.GetByteCount(Prompt) > PromptMaxBytes) found.Add((Field.Prompt, "The prompt is longer than 32 KB"));
        if (Action == ReminderAction.Command && CommandProblem(Command) is { } command) found.Add((Field.Command, command));
        if (Auto && Action == ReminderAction.Remind) found.Add((Field.Auto, "Run automatically needs an action: a session or a command"));
        found.AddRange(LateProblems().Select(x => (Field.Late, x)));
        return found.ToValueList();
    }

    internal IEnumerable<string> LateProblems()
    {
        if (LateRules.Count > MaxLateRules) yield return $"At most {MaxLateRules} late rules";
        if (LateRules.Select(x => x.After).Distinct().Count() != LateRules.Count) yield return "Two late rules have the same time";
        foreach (var rule in LateRules)
        {
            var after = AgentReminders.LateRule.DurationText(rule.After);
            if (!(rule.After is >= When.MinDuration and <= When.MaxDuration))
                yield return "A late rule's time must be between 1 minute and 366 days";
            if (rule.Then == AgentReminders.LateRule.Kind.Prompt && Action is not (ReminderAction.Resume or ReminderAction.New))
                yield return $"The rule after {after} gives a prompt, which needs a session to resume or start";
            var problem = rule.Then switch
            {
                AgentReminders.LateRule.Kind.Prompt => PromptProblem(rule.Text),
                AgentReminders.LateRule.Kind.Command => CommandProblem(rule.Text),
                _ => null,
            };
            if (problem is not null) yield return $"The rule after {after}: {problem.ToLowerInvariant()}";
        }
    }

    internal sealed class Refusal : Exception, IEquatable<Refusal>
    {
        internal enum Kinds { NotDue, NotScheduled, NotClosed, NotLaunched, Invalid }
        internal Kinds Kind { get; }
        internal ReminderStatus? Status { get; }

        private Refusal(Kinds kind, string message, ReminderStatus? status = null) : base(message) => (Kind, Status) = (kind, status);
        internal static Refusal NotDue() => new(Kinds.NotDue, "it is not due yet; change its time with edit instead");
        internal static Refusal NotScheduled(ReminderStatus status) => new(Kinds.NotScheduled, $"it is {status.Raw()} already; reopen it first", status);
        internal static Refusal NotClosed() => new(Kinds.NotClosed, "it is still scheduled");
        internal static Refusal NotLaunched() => new(Kinds.NotLaunched, "it did not start a session; use done or dismiss instead");
        internal static Refusal Invalid(string message) => new(Kinds.Invalid, message);
        public bool Equals(Refusal? other) => other is not null && Kind == other.Kind && Status == other.Status && Message == other.Message;
        public override bool Equals(object? obj) => Equals(obj as Refusal);
        public override int GetHashCode() => HashCode.Combine(Kind, Status, Message);

    }

    internal Reminder Snoozed(DateTimeOffset until, DateTimeOffset now)
    {
        if (State(now) != ReminderState.Due) throw Status == ReminderStatus.Scheduled ? Refusal.NotDue() : Refusal.NotScheduled(Status);
        if (until.WholeSecond() <= now) throw Refusal.Invalid("the snooze time is in the past");
        var r = this with { SnoozedUntil = until, HandledAt = null };
        return Repeating is null && RanTimes.Contains(until.WholeSecond())
            ? r with { HandledAt = until, LastRunFor = until } : r;
    }

    internal Reminder Closed(ReminderStatus status, string by, DateTimeOffset now)
    {
        if (Status != ReminderStatus.Scheduled) throw Refusal.NotScheduled(Status);
        return this with { Status = status, ClosedAt = now, ClosedBy = by };
    }

    /// <summary>Commands (including a late command on a session reminder) record an exit status. Session launches never do.</summary>
    internal bool CanRunFromHistory => Status is ReminderStatus.Dismissed or ReminderStatus.Expired;

    internal bool WasLaunched => Status == ReminderStatus.Done && ClosedBy == "launch" && LaunchedAt is not null &&
        Action is ReminderAction.Resume or ReminderAction.New && ExitStatus is null;
    internal bool SeenThisFire => Status == ReminderStatus.Scheduled && SeenAt >= FireAt;

    internal enum Phase { Started, Ran, Seen, Done }
    internal Phase? AgentPhase => !WasLaunched ? null : AgentDoneAt is not null ? Phase.Done : SeenAt is not null ? Phase.Seen :
        AutomaticRunAt is not null ? Phase.Ran : Phase.Started;

    internal bool AwaitsAgent(DateTimeOffset now) =>
        AgentPhase is Phase.Started or Phase.Ran && LaunchedAt is { } at && now.Since(at) < 120;

    internal Reminder MarkedSeen(string by, string? note, DateTimeOffset now)
    {
        if (!WasLaunched && State(now) != ReminderState.Due)
            throw Status == ReminderStatus.Scheduled ? Refusal.NotDue() : Refusal.NotLaunched();
        return AgentDoneAt is not null ? this : this with { SeenAt = now, AgentBy = by, AgentNote = note ?? AgentNote };
    }

    internal Reminder MarkedDone(string by, string? note, DateTimeOffset now)
    {
        var r = WasLaunched ? this : Closed(ReminderStatus.Done, by, now);
        return r with { AgentDoneAt = now, AgentBy = by, AgentNote = note ?? AgentNote };
    }

    internal Reminder Launched(string? sessionID, DateTimeOffset now, bool automatic = false, Reminder? beforeLaunch = null)
    {
        var r = Closed(ReminderStatus.Done, "launch", now);
        // Compare values as well as times: the store rounds marks to whole seconds.
        if (beforeLaunch is null || (SeenAt, AgentDoneAt, AgentBy, AgentNote) ==
            (beforeLaunch.SeenAt, beforeLaunch.AgentDoneAt, beforeLaunch.AgentBy, beforeLaunch.AgentNote))
            r = r.ClearAgentMarks();
        return r with { LaunchedAt = now, LaunchedSessionID = sessionID, AutomaticRunAt = automatic ? now : null, ExitStatus = null };
    }

    internal Reminder RanCommand(int status, DateTimeOffset startedAt, DateTimeOffset now, Reminder? beforeLaunch = null)
    {
        var r = status == 0 && Status == ReminderStatus.Scheduled ? Launched(null, now, beforeLaunch: beforeLaunch) : this;
        return r with { LastRunAt = startedAt, ExitStatus = status,
            LastRunFor = LastRunFor == FireAt || startedAt < FireAt && now >= FireAt ? FireAt : null };
    }

    internal static string? LogName(string id, DateTimeOffset at) =>
        IDForm().IsMatch(id) ? FormattableString.Invariant($"{id}-{(long)at.Unix()}.log") : null;
    internal string? LastLogName => LastRunAt is { } at ? LogName(Id, at) : null;

    internal enum Handling { Panel, Run, Expire }
    internal bool NeedsHandling(DateTimeOffset now) => State(now) == ReminderState.Due && (HandledAt is null || HandledAt < FireAt);
    internal double? Lateness => HandledAt is { } at && at >= FireAt ? at.Since(FireAt) : null;
    internal LateRule? LateRule(double lateness) => LateRules.Where(x => x.After <= lateness).MaxBy(x => x.After);
    internal LateRule? AppliedRule => Lateness is { } late ? LateRule(late) : null;

    internal Reminder Applying(LateRule? rule) => rule?.Then switch
    {
        AgentReminders.LateRule.Kind.Prompt => this with { Prompt = rule.Text },
        AgentReminders.LateRule.Kind.Command => this with { Action = ReminderAction.Command, Command = rule.Text, SessionID = null, CloseWhenDone = false },
        _ => this,
    };

    internal Reminder Effective => Applying(AppliedRule);
    internal bool RunsAutomatically(LateRule? under) =>
        Auto && under?.Then != AgentReminders.LateRule.Kind.Remind && Applying(under).Action != ReminderAction.Remind;

    internal Handling HandlingAt(double lateness, bool allowed)
    {
        var rule = LateRule(lateness);
        if (rule?.Then == AgentReminders.LateRule.Kind.Expire) return Handling.Expire;
        return allowed && RunsAutomatically(rule) ? Handling.Run : Handling.Panel;
    }

    internal const int AutomaticRunsPerPass = 5;

    /// <summary>Roll open repeats, then handle each due fire once, oldest first. Skipped runs keep their panels.</summary>
    internal static (ValueList<string> Runs, ValueList<string> Skipped) HandleDue(List<Reminder> reminders, DateTimeOffset now, bool allowed,
        int maxRuns = AutomaticRunsPerPass, TimeZoneInfo? calendar = null, Func<Reminder, bool>? exclude = null)
    {
        var runs = new List<string>();
        var skipped = new List<string>();
        for (var i = 0; i < reminders.Count; i++)
            if (exclude?.Invoke(reminders[i]) != true && reminders[i].NeedsRoll(now, calendar)) reminders[i] = reminders[i].Roll(now, calendar);
        foreach (var i in Enumerable.Range(0, reminders.Count).OrderBy(i => reminders[i].FireAt))
        {
            var r = reminders[i];
            if (exclude?.Invoke(r) == true || !r.NeedsHandling(now)) continue;
            var handling = r.HandlingAt(now.Since(r.FireAt), allowed);
            r = r with { HandledAt = now };
            if (handling == Handling.Expire) r = r.Closed(ReminderStatus.Expired, "rule", now);
            if (handling == Handling.Run) (runs.Count < maxRuns ? runs : skipped).Add(r.Id);
            reminders[i] = r;
        }
        return (runs.ToValueList(), skipped.ToValueList());
    }

    internal Reminder Reopened()
    {
        if (Status == ReminderStatus.Scheduled) throw Refusal.NotClosed();
        var r = ClearAgentMarks() with { Status = ReminderStatus.Scheduled, ClosedAt = null, ClosedBy = "", SnoozedUntil = null };
        if (ClosedBy != "launch" && !(LastRunFor >= DueAt || LastRunAt >= DueAt || LaunchedAt >= DueAt)) return r;
        var ranFor = ClosedBy == "launch" ? FireAt : DueAt;
        if (Repeating is null && ClosedBy == "launch" && SnoozedUntil is not null)
            r = r with { RanTimes = Ahead(RanTimes.Append(ranFor), null) };
        return r with
        {
            HandledAt = HandledAt >= DueAt ? HandledAt : DueAt,
            LastRunFor = LastRunFor >= ranFor ? LastRunFor : ranFor,
        };
    }

    internal Reminder Edited(Func<Reminder, Reminder> change, DateTimeOffset? now = null, string? home = null, bool checkUnusedFolder = true,
        Func<string, bool>? folderExists = null, Func<Reminder, bool>? hasRunClaim = null)
    {
        if (Status != ReminderStatus.Scheduled) throw Refusal.NotScheduled(Status);
        var r = change(this);
        var due = r.DueAt.WholeSecond();
        var moved = due != DueAt.WholeSecond();
        r = r with { DueAt = moved ? due : DueAt };
        if (moved)
        {
            r = r with { SnoozedUntil = null, HandledAt = null, LastRunFor = null, RanTimes = RanTimes };
            var claimed = LastRunFor != DueAt && (now is null || DueAt > now) && hasRunClaim?.Invoke(this) == true;
            r = r.RememberRun(this, now, claimed).RecallRun();
        }
        var problems = r.Problems(moved ? now : null, home, checkUnusedFolder, folderExists);
        if (problems.Count != 0) throw Refusal.Invalid(problems[0].Message);
        return r;
    }

    internal bool NeedsRoll(DateTimeOffset now, TimeZoneInfo? calendar = null) =>
        Repeating is not null && State(now) == ReminderState.Due && Repeating.Next(DueAt, FireAt, calendar) <= now;

    internal Reminder RememberRun(Reminder old, DateTimeOffset? now, bool claimed = false) =>
        this with { RanTimes = Ahead(old.LastRunFor == old.DueAt || claimed ? RanTimes.Append(old.DueAt) : RanTimes, now) };

    internal Reminder RecallRun() =>
        RanTimes.Any(time => time.WholeSecond() == DueAt.WholeSecond())
            ? this with { HandledAt = DueAt, LastRunFor = DueAt } : this;

    private static ValueList<DateTimeOffset> Ahead(IEnumerable<DateTimeOffset> times, DateTimeOffset? after) =>
        times.Where(time => after is null || time > after).Select(time => time.WholeSecond()).Distinct().Order().ToValueList();

    /// <summary>Move this occurrence. A missed one does not use up --times; one whose command ran does: it failed, or the reminder was dismissed meanwhile and reopened.</summary>
    internal Reminder Roll(DateTimeOffset now, TimeZoneInfo? calendar)
    {
        var latest = Repeating?.Latest(DueAt, now, calendar);
        if (!(latest > FireAt)) return this;
        var rollTarget = latest;
        var series = Repeating!;
        if (LastRunAt >= DueAt || LastRunFor >= DueAt)
        {
            if (series.Left <= 0) return this with { Repeating = null };
            series = series with { Left = series.Left - 1 };
        }
        // A slept-through slot uses a run only if it belongs to this schedule and already ran.
        foreach (var time in RanTimes.Where(time => time > DueAt && time < latest && time != LastRunFor))
        {
            if (series.Left is not { } left || series.Latest(DueAt.WholeSecond(), time, calendar) != time) continue;
            if (left == 0) { latest = time; break; }
            series = series with { Left = left - 1 };
        }
        return (ClearAgentMarks() with
        {
            DueAt = latest.Value, SnoozedUntil = null, HandledAt = null, Repeating = latest == rollTarget ? series : null,
            LastRunFor = LastRunFor >= latest ? null : LastRunFor,
        }).RecallRun();
    }

    /// <summary>The app and CLI call this in the same change that closed the old occurrence, so Undo takes both back.
    /// A failed command stays due; its next time replaces it (<see cref="Roll"/>), so failures never pile up.</summary>
    internal static void FollowSeries(List<Reminder> reminders, DateTimeOffset now, TimeZoneInfo? calendar = null,
        Func<Reminder, bool>? exclude = null, Dictionary<string, string>? successors = null)
    {
        var count = reminders.Count;
        for (var i = 0; i < count; i++)
        {
            var old = reminders[i];
            if (old.Repeating is not { } series || exclude?.Invoke(old) == true ||
                old.Status is not (ReminderStatus.Done or ReminderStatus.Expired)) continue;
            reminders[i] = old with { Repeating = null };
            if (series.Left <= 0 || series.Next(old.DueAt, now, calendar) is not { } next) continue;
            if (series.Left is { } left)
            {
                left -= 1 + old.RanTimes.Count(time => time > old.DueAt && time < next &&
                    series.Latest(old.DueAt, time, calendar) == time);
                if (left < 0) continue;
                series = series with { Left = left };
            }
            var id = NewID(reminders.Select(r => r.Id).ToHashSet(StringComparer.Ordinal));
            successors?.Add(id, old.Id);
            reminders.Add(new Reminder(id, old.Title, next, now, old.CreatedBy)
            {
                Notes = old.Notes, Action = old.Action, Agent = old.Agent, SessionID = old.SessionID, Cwd = old.Cwd,
                Prompt = old.Prompt, CloseWhenDone = old.CloseWhenDone, ConfigDir = old.ConfigDir, Command = old.Command,
                Auto = old.Auto, LateRules = old.LateRules, Push = old.Push, SessionName = old.SessionName, Subject = old.Subject,
                OriginSessionID = old.OriginSessionID, OriginCwd = old.OriginCwd, OriginAgent = old.OriginAgent,
                Repeating = series, RanTimes = Ahead(old.RanTimes, now),
            }.RecallRun());
        }
    }

    internal static void Prune(List<Reminder> reminders, DateTimeOffset now) =>
        reminders.RemoveAll(r => r.Status != ReminderStatus.Scheduled && now.Since(r.ClosedAt ?? now) > KeepClosed);

    private static Dictionary<string, Reminder> ByID(IEnumerable<Reminder> reminders)
    {
        var map = new Dictionary<string, Reminder>(StringComparer.Ordinal);
        foreach (var reminder in reminders) map.TryAdd(reminder.Id, reminder);
        return map;
    }

    /// <summary>Undo stores the old records that changed, including null for an added record.</summary>
    internal static Dictionary<string, Reminder?> Changes(IEnumerable<Reminder> from, IEnumerable<Reminder> to)
    {
        var (before, after) = (ByID(from), ByID(to));
        var changes = new Dictionary<string, Reminder?>(StringComparer.Ordinal);
        foreach (var id in before.Keys.Union(after.Keys, StringComparer.Ordinal))
        {
            var old = before.GetValueOrDefault(id);
            if (old != after.GetValueOrDefault(id)) changes[id] = old;
        }
        return changes;
    }

    internal Reminder ClearAgentMarks() => this with { AutomaticRunAt = null, SeenAt = null, AgentDoneAt = null, AgentBy = null, AgentNote = null };

    internal enum AgentMark { Seen, Done, Dismissed }
    internal const double AgentMarkFreshSeconds = 120;

    /// <summary>Fresh marks from a change by the CLI, in file order.</summary>
    internal static ValueList<(string Id, AgentMark Mark)> AgentMarks(IEnumerable<Reminder> from, IEnumerable<Reminder> to, DateTimeOffset now, double fresh = AgentMarkFreshSeconds)
    {
        var before = ByID(from);
        bool Recent(DateTimeOffset? at) => at is { } value && now.Since(value) <= fresh;
        var marks = new List<(string, AgentMark)>();
        foreach (var r in to)
        {
            if (!before.TryGetValue(r.Id, out var old)) continue;
            if (r.AgentDoneAt != old.AgentDoneAt && Recent(r.AgentDoneAt)) marks.Add((r.Id, AgentMark.Done));
            else if (r.SeenAt != old.SeenAt && Recent(r.SeenAt)) marks.Add((r.Id, AgentMark.Seen));
            else if (old.Status == ReminderStatus.Scheduled && r.Status == ReminderStatus.Dismissed && !ReservedBy.Contains(r.ClosedBy) && Recent(r.ClosedAt))
                marks.Add((r.Id, AgentMark.Dismissed));
        }
        return marks.ToValueList();
    }

    internal Reminder KeepingRunTimes(Reminder current) =>
        this with { RanTimes = Ahead(RanTimes.Concat(current.RanTimes), after: null) };

    /// <summary>An edit or Undo made from an older copy keeps newer handling, last run and marks.</summary>
    internal Reminder KeepingRunState(Reminder current)
    {
        var r = KeepingRunTimes(current);
        if (current.HandledAt is { } handled && (HandledAt is null || HandledAt < handled)) r = r with { HandledAt = handled };
        if (current.LastRunAt is { } ran && (LastRunAt is null || LastRunAt < ran)) r = r with { LastRunAt = ran, LastRunFor = current.LastRunFor, ExitStatus = current.ExitStatus };
        var at = new[] { current.SeenAt, current.AgentDoneAt }.Max();
        var old = new[] { SeenAt, AgentDoneAt }.Max();
        if (at is not null && (old is null || old < at))
            r = r with { SeenAt = current.SeenAt, AgentDoneAt = current.AgentDoneAt, AgentBy = current.AgentBy, AgentNote = current.AgentNote };
        return r;
    }

    internal static Dictionary<string, Reminder?> Swap(List<Reminder> reminders, IReadOnlyDictionary<string, Reminder?> to, bool keepRunState = true)
    {
        var replaced = new Dictionary<string, Reminder?>(StringComparer.Ordinal);
        foreach (var (id, record) in to)
        {
            var index = reminders.FindIndex(x => x.Id == id);
            replaced[id] = index < 0 ? null : reminders[index];
            if (index >= 0 && record is not null) reminders[index] = keepRunState ? record.KeepingRunState(reminders[index]) : record;
            else if (index >= 0) reminders.RemoveAt(index);
            else if (record is not null) reminders.Add(record);
        }
        return replaced;
    }

    /// <summary>Due first, then by fire time. Closed reminders are last, newest first.</summary>
    internal static ValueList<Reminder> Sorted(IEnumerable<Reminder> reminders, DateTimeOffset now) => reminders
        .OrderBy(r => r.Status != ReminderStatus.Scheduled ? 2 : r.State(now) == ReminderState.Due ? 0 : 1)
        .ThenBy(r => r.Status == ReminderStatus.Scheduled ? r.FireAt.UtcTicks : -(r.ClosedAt ?? Dates.DistantPast).UtcTicks)
        .ToValueList();

    [GeneratedRegex(@"\A[0-9a-f]{8}\z", RegexOptions.CultureInvariant)]
    private static partial Regex IDForm();
    [GeneratedRegex(@"(?<!\r)\n", RegexOptions.CultureInvariant)]
    private static partial Regex LineFeed();
}

internal sealed record ReminderFile
{
    internal const int CurrentVersion = 1;
    internal long Version { get; set; } = CurrentVersion;
    internal ValueList<Reminder> Reminders { get; set; }
    internal RunRecord Runs { get; set; } = new();

    internal ReminderFile(ValueList<Reminder>? reminders = null) => Reminders = reminders ?? [];
    internal sealed class TooNew(long version) : Exception
    {
        internal long Version { get; } = version;
    }

    internal static ReminderFile FromJson(JsonNode? json)
    {
        var o = Json.Object(json);
        var version = o.Read("version", Json.Long) ?? CurrentVersion;
        if (version > CurrentVersion) throw new TooNew(version);
        return new(o.Read("reminders", x => Json.List(x, Reminder.FromJson))) { Version = version };
    }

    internal JsonObject ToJson() => Json.Object(("version", Version), ("reminders", Json.Array(Reminders.Select(x => x.ToJson()))));
}

internal sealed record LateRule
{
    internal enum Kind { Run, Remind, Prompt, Command, Expire }

    internal double After { get; init; }
    internal Kind Then { get; init; }
    internal string Text { get; init; }

    internal LateRule(double after, Kind then, string text = "") =>
        (After, Then, Text) = (after, then, then is Kind.Prompt or Kind.Command ? text : "");

    internal static LateRule FromJson(JsonNode? json)
    {
        var o = Json.Object(json);
        var after = o.Need("after", Json.Double);
        if (!(after is >= When.MinDuration and <= When.MaxDuration))
            throw new DecodeException("a late rule's time must be 1 minute to 366 days");
        return new(after, o.Need("then", Json.Word<Kind>), o.Read("text", Json.Text) ?? "");
    }

    internal JsonObject ToJson() => Json.Object(("after", After), ("then", Then.Raw()), ("text", Text));

    internal static LateRule Parse(string duration, string then)
    {
        double after;
        try { after = When.Duration(duration); }
        catch (When.Invalid) { throw new When.Invalid($"--if-late takes a duration like 1h or 1d first, not '{duration}'"); }
        var parts = then.Split('=', 2);
        if (RawValue.Parse<Kind>(parts[0]) is not { } kind || (parts.Length == 2) != (kind is Kind.Prompt or Kind.Command))
            throw new When.Invalid($"--if-late {duration} takes run, remind, expire, prompt=<text> or command=<text>, not '{then}'");
        return new(after, kind, parts.Length == 2 ? parts[1] : "");
    }

    internal string ThenText => Then is Kind.Prompt or Kind.Command ? $"{Then.Raw()}={Text}" : Then.Raw();

    internal string Summary => Then switch
    {
        Kind.Run => "run as planned",
        Kind.Remind => "remind only",
        Kind.Prompt => "a different prompt",
        Kind.Command => "a different command",
        _ => "expire",
    };

    internal static string DurationText(double seconds)
    {
        var rest = (long)(seconds / 60);
        var text = "";
        foreach (var (unit, minutes) in new[] { ("d", 1440), ("h", 60), ("m", 1) })
        {
            if (rest < minutes) continue;
            text += FormattableString.Invariant($"{rest / minutes}{unit}");
            rest %= minutes;
        }
        return text.Length == 0 ? "0m" : text;
    }
}
