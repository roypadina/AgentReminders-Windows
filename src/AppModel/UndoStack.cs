namespace AgentReminders;

/// <summary>
/// Undo and redo for the whole app (Swift: `UndoManager`). An action registers what takes it back; when that runs, whatever it registers is
/// the redo, and the other way round. So an action that registers its own opposite can be undone and redone without end.
/// </summary>
internal sealed class UndoStack
{
    /// <summary>Older ones are forgotten.</summary>
    internal const int Most = 50;

    private readonly List<(string Name, Action Run)> undo = [], redo = [];
    private bool undoing, redoing, retry;

    internal string CurrentAction => redoing ? "redo" : "undo";
    internal bool CanUndo => undo.Count > 0;
    internal bool CanRedo => redo.Count > 0;
    /// <summary>"Undo Dismiss"; "Undo" when there is nothing.</summary>
    internal string UndoTitle => undo.Count > 0 ? $"Undo {undo[^1].Name}" : "Undo";
    internal string RedoTitle => redo.Count > 0 ? $"Redo {redo[^1].Name}" : "Redo";

    internal void Register(string name, Action run)
    {
        var list = undoing ? redo : undo;
        if (!undoing && !redoing) redo.Clear();
        list.Add((name, run));
        if (list.Count > Most) list.RemoveAt(0);
    }

    internal bool Undo() => Take(undo, ref undoing);
    internal bool Redo() => Take(redo, ref redoing);

    internal void Clear() { undo.Clear(); redo.Clear(); }
    internal void Retry() => retry = true;

    private bool Take(List<(string Name, Action Run)> list, ref bool now)
    {
        if (list.Count == 0) return false;
        var last = list[^1];
        list.RemoveAt(list.Count - 1);
        now = true;
        try
        {
            last.Run();
            return retry;
        }
        finally
        {
            now = false;
            if (retry) list.Add(last);
            retry = false;
        }
    }
}
