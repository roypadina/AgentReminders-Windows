using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace AgentReminders;

/// <summary>What an agent that ended at once left on its console: the reason, in its own words.</summary>
internal static class LastWords
{
    private const int MaxLines = 3, MaxLength = 240;

    /// <summary>The last lines that fit, as one line of plain text. Null: nothing was said.</summary>
    internal static string? Of(IReadOnlyList<string> rows, int width)
    {
        var lines = new List<string>();
        var wrapped = false;
        foreach (var row in rows)
        {
            // The console breaks a long line at its edge, also inside a word.
            if (wrapped) lines[^1] += row;
            else lines.Add(row);
            wrapped = row.Length >= width && !row.EndsWith(' ');
        }
        var words = "";
        var left = MaxLines;
        for (var i = lines.Count - 1; i >= 0 && left > 0; i--)
        {
            var line = PromptTemplate.Clean(string.Concat(lines[i].Select(c => c is >= '\u2500' and <= '\u259F' ? ' ' : c)), int.MaxValue);  // no frames
            line = string.Join(' ', line.Split(' ', StringSplitOptions.RemoveEmptyEntries));
            if (line.Length == 0) continue;
            if (words.Length == 0) words = Text.Count(line) > MaxLength ? Text.Prefix(line, MaxLength) + "…" : line;
            else if (Text.Count(words) + Text.Count(line) >= MaxLength) break;
            else words = line + " " + words;
            left--;
        }
        return words.Length == 0 ? null : words;
    }

    /// <summary>The console's row now. Null: no console.</summary>
    internal static int? Row() => OperatingSystem.IsWindows() && Screen(out var info) is { } screen ? Closed(screen, info.CursorY) : null;

    /// <summary>What was written since <paramref name="row"/>, or on the whole screen when it was cleared meanwhile.</summary>
    internal static string? Since(int? row)
    {
        if (row is not { } start || !OperatingSystem.IsWindows() || Screen(out var info) is not { } screen) return null;
        using (screen)
        {
            var rows = new List<string>();
            for (int y = start <= info.CursorY ? start : 0; y <= info.CursorY; y++) rows.Add(Read(screen, y, info.Width));
            return Of(rows, info.Width);
        }
    }

    private static int Closed(SafeFileHandle screen, int row)
    {
        screen.Dispose();
        return row;
    }

    [SupportedOSPlatform("windows")]
    private static SafeFileHandle? Screen(out ScreenInfo info)
    {
        info = default;
        // The screen that is shown, also when our own output goes elsewhere.
        var screen = CreateFile("CONOUT$", 0xC0000000, FileShare.ReadWrite, 0, FileMode.Open, 0, 0);
        if (!screen.IsInvalid && GetConsoleScreenBufferInfo(screen, out info)) return screen;
        screen.Dispose();
        return null;
    }

    [SupportedOSPlatform("windows")]
    private static unsafe string Read(SafeFileHandle screen, int row, int width)
    {
        var text = new char[width];
        fixed (char* target = text)
            return ReadConsoleOutputCharacter(screen, target, (uint)width, (uint)row << 16, out var count) ? new string(text, 0, (int)count) : "";
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ScreenInfo
    {
        internal short Width, Height, CursorX, CursorY;
        internal ushort Colors;
        internal short Left, Top, Right, Bottom, MaxWidth, MaxHeight;
    }

    [DllImport("kernel32", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string name, uint access, FileShare share, nint security, FileMode mode, uint flags, nint template);

    [DllImport("kernel32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetConsoleScreenBufferInfo(SafeFileHandle screen, out ScreenInfo info);

    [DllImport("kernel32", EntryPoint = "ReadConsoleOutputCharacterW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern unsafe bool ReadConsoleOutputCharacter(SafeFileHandle screen, char* text, uint length, uint at, out uint count);
}
