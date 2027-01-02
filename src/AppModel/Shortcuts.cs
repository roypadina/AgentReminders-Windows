namespace AgentReminders;

internal sealed record Shortcut(ActionKind Action, string Gesture, bool ListOnly = false, bool LeaveTextEditing = false);

internal static class Shortcuts
{
    internal static ValueList<Shortcut> All { get; } = [
        new(ActionKind.New, "Ctrl+N"), new(ActionKind.History, "Ctrl+H"), new(ActionKind.Settings, "Ctrl+,"),
        new(ActionKind.Undo, "Ctrl+Z", LeaveTextEditing: true),
        new(ActionKind.Redo, "Ctrl+Y", LeaveTextEditing: true),
        new(ActionKind.Redo, "Ctrl+Shift+Z", LeaveTextEditing: true),
        new(ActionKind.Run, "Ctrl+Enter", LeaveTextEditing: true), new(ActionKind.Done, "Ctrl+D", LeaveTextEditing: true),
        new(ActionKind.Dismiss, "Ctrl+Delete", LeaveTextEditing: true),
        new(ActionKind.Reopen, "Ctrl+Shift+R", LeaveTextEditing: true), new(ActionKind.Edit, "Ctrl+E", LeaveTextEditing: true),
        new(ActionKind.CopyForAgent, "Ctrl+Shift+C", LeaveTextEditing: true),
        new(ActionKind.Delete, "Delete", ListOnly: true, LeaveTextEditing: true),
        new(ActionKind.Exit, "Ctrl+Q"),
    ];

    internal static string? For(ActionKind kind) => All.FirstOrDefault(s => s.Action == kind)?.Gesture;
}
