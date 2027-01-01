using System.Globalization;
using System.Text.RegularExpressions;

namespace AgentReminders;

internal enum MainFilter { Due, Upcoming, Snoozed, Done, Dismissed, Expired, All }
internal enum MainGroup { None, Session, Agent, Folder }
internal sealed record FilterItem(MainFilter Filter, string Title, int Count);
internal sealed record SearchToken(string Title, string Query);
internal sealed record ListGroup(string Title, SearchToken? Token, ValueList<ReminderRow> Rows);
internal sealed record EmptyList(string Title, string? Text = null, ValueList<ActionButton>? Buttons = null);
internal sealed record ReminderRow(string ID, string Title, string Kind, string Symbol, Tone Tone, string Age,
    string? Place, string? Owner, ValueList<Pill> Pills, bool Strong = false, bool Dimmed = false,
    string? StateSentence = null, string? Tooltip = null);

internal static partial class ReminderSearch
{
    [GeneratedRegex("""\b(session|folder):("[^"]*"|\S+)""", RegexOptions.CultureInvariant)]
    private static partial Regex TokenPattern();

    internal static bool Matches(Reminder r, string query, string home = "")
    {
        foreach (Match token in TokenPattern().Matches(query).Reverse())
        {
            var value = token.Groups[2].Value.Trim('"');
            if (value.Length == 0) return false;
            var matches = token.Groups[1].Value == "session"
                ? new[] { r.SessionID, r.LaunchedSessionID, r.CreatedBy, r.OriginSessionID }
                    .Any(id => id?.StartsWith(value, StringComparison.Ordinal) == true)
                : new[] { r.Cwd, Look.Folder(r, home), r.OriginCwd, Look.OriginFolder(r, home) }
                    .Any(path => !string.IsNullOrEmpty(path) && Paths.Same(path, value));
            if (!matches) return false;
            query = query.Remove(token.Index, token.Length);
        }

        var searchable = string.Join('\n', r.Title, r.Notes, r.Prompt, r.SessionID, r.Cwd, Look.Folder(r, home),
            r.Action == ReminderAction.Remind ? "" : r.Agent.Title(), r.SessionName, r.Subject, r.OriginSessionID,
            r.OriginCwd, Look.OriginFolder(r, home));
        return query.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .All(word => CultureInfo.CurrentCulture.CompareInfo.IndexOf(searchable, word, CompareOptions.IgnoreCase) >= 0);
    }

    internal static SearchToken? Token(Reminder r, MainGroup group, string home = "")
    {
        if (group != MainGroup.Folder && (r.OriginSessionID ?? (r.Action == ReminderAction.Resume ? r.SessionID : null)) is { } id)
            return new("Show Only This Session", $"session:{id}");
        var folder = Look.Folder(r, home);
        if (folder.Length == 0) return null;
        return new("Show Only This Folder", folder.Contains(' ') ? $"folder:\"{folder}\"" : $"folder:{folder}");
    }
}

internal sealed class MainView
{
    internal HashSet<string> Selection { get; } = new(StringComparer.Ordinal);
    internal string Search { get; private set; } = "";
    internal MainFilter Current(Store store) => RawValue.Parse<MainFilter>(Json.AsText(store.Preference("mainFilter"))) ??
        (store.Due.Any() ? MainFilter.Due : MainFilter.Upcoming);
    internal MainGroup Group(Store store) => RawValue.Parse<MainGroup>(Json.AsText(store.Preference("mainGroup"))) ?? MainGroup.None;
    internal static bool Includes(MainFilter filter, Reminder r, DateTimeOffset now) => filter == MainFilter.All || (int)filter == (int)r.State(now);
    internal ValueList<FilterItem> Filters(Store store) => Enum.GetValues<MainFilter>()
        .Select(f => new FilterItem(f, f.ToString(), store.Reminders.Count(r => Includes(f, r, store.Now)))).ToValueList();

    internal void SetFilter(Store store, MainFilter filter) => store.SetPreference("mainFilter", filter.Raw());
    internal void SetGroup(Store store, MainGroup group) => store.SetPreference("mainGroup", group.Raw());
    internal void SetSearch(Store store, string search)
    {
        Search = search;
        Prune(store);
        store.NotifyChanged();
    }
    private IEnumerable<Reminder> Visible(Store store, MainFilter filter) => Reminder.Sorted(store.Reminders, store.Now)
        .Where(r => Includes(filter, r, store.Now) && ReminderSearch.Matches(r, Search, store.Home));

    internal void Prune(Store store)
    {
        if (Selection.Count > 0) Selection.IntersectWith(Visible(store, Current(store)).Select(r => r.Id));
    }

    internal void Reveal(Store store, Reminder r)
    {
        if (!ReminderSearch.Matches(r, Search, store.Home)) Search = "";
        if (!Includes(Current(store), r, store.Now)) SetFilter(store, (MainFilter)r.State(store.Now));
        Selection.Clear();
        Selection.Add(r.Id);
    }

    internal ValueList<ListGroup> Sections(Store store)
    {
        var filter = Current(store);
        var group = Group(store);
        return Visible(store, filter).GroupBy(r => SectionTitle(r, group, store.Home), StringComparer.Ordinal)
            .Select(set => new ListGroup(set.Key, group == MainGroup.None ? null : ReminderSearch.Token(set.First(), group, store.Home),
                set.Select(r => Row(store, r, filter == MainFilter.All)).ToValueList())).ToValueList();
    }

    internal static string SectionTitle(Reminder r, MainGroup group, string home)
    {
        var folder = Look.Folder(r, home);
        if (group == MainGroup.None) return "";
        if (group == MainGroup.Agent) return r.Action is ReminderAction.Remind or ReminderAction.Command ? "No agent" : r.Agent.Title();
        if (group == MainGroup.Folder) return folder.Length == 0 ? "No folder" : folder;
        if (r.SessionName is not null) return r.SessionName;
        if (r.OriginSessionID is { } origin) return $"{(r.OriginAgent ?? r.Agent).Title()} {Text.Prefix(origin, 8)}…";
        if (r.Action == ReminderAction.Remind) return "No session";
        var action = r.Action switch
        {
            ReminderAction.Resume => $"{r.Agent.Title()} {Text.Prefix(r.SessionID ?? "", 8)}…",
            ReminderAction.New => $"New {r.Agent.Title()} session",
            _ => "Commands",
        };
        return folder.Length == 0 ? action : $"{action} — {folder}";
    }

    internal EmptyList Empty(Store store)
    {
        if (Search.Length > 0) return new($"No results for “{Search}”", "Check the spelling or try a different search.");
        return Current(store) switch
        {
            MainFilter.Due => new("Nothing is due", "A reminder shows here when its time comes."),
            MainFilter.Snoozed => new("Nothing is snoozed", "Snoozed reminders wait here until their new time."),
            MainFilter.Expired => new("Nothing has expired", "A reminder that was too late for its own rules expires here, without a pop-up."),
            MainFilter.Done => new("No done reminders", "Done reminders are kept here for 30 days."),
            MainFilter.Dismissed => new("No dismissed reminders", "Dismissed reminders are kept here for 30 days."),
            _ => new("No reminders yet", "Your agents add them with agent-reminders add, or add one yourself.",
                [new("New Reminder", ActionKind.New, !store.ChangesOff, Prominent: true), new("Set Up Agents…", ActionKind.SetUpAgents)]),
        };
    }

    internal static ReminderRow Row(Store store, Reminder r, bool showState)
    {
        var state = r.State(store.Now);
        var failed = store.Failures.ContainsKey(r.Id) && state == ReminderState.Due;
        var pills = new Pill?[] { failed ? Look.Failed(r.Effective) : showState && state == ReminderState.Due ? new("Due", Tone.Turn, Symbol: "bell.badge") : null,
            Look.AgentPill(r) }.OfType<Pill>().ToValueList();
        return new(r.Id, r.Title, Look.ActionLabel(r), state == ReminderState.Snoozed ? "moon.zzz" : Look.Symbol(r),
            Look.Role(state, failed), Remind.Label(r.Status == ReminderStatus.Scheduled ? r.FireAt : r.ClosedAt ?? r.FireAt, store.Now, store.Calendar),
            Look.Line(showState && state != ReminderState.Due ? state.ToString() : null, Look.ListLine(r, store.Home)), Look.Extras(r),
            pills, state == ReminderState.Due, state is ReminderState.Dismissed or ReminderState.Expired,
            Look.AgentLine(r) ?? state.ToString(), Look.OriginFolder(r, store.Home));
    }
}
