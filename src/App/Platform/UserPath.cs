using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;

namespace AgentReminders.App;

/// <summary>Preserves other PATH entries, unexpanded variables and the registry value type.</summary>
internal static class UserPath
{
    private const string Key = "Environment", Name = "Path", Marker = "command-path-added", Prefix = "added\n";
    private const string Command = "agent-reminders.exe";
    private static string Bin => Path.Combine(AppContext.BaseDirectory, "bin");
    internal static string CommandPath => Path.Combine(Bin, Command);

    internal static void Register(string home)
    {
        var bin = Bin;
        if (bin.Contains(';') || !File.Exists(Path.Combine(bin, Command))) return;
        var marker = Path.Combine(home, Marker);
        var previous = ReadMarker(marker);
        var old = previous.StartsWith(Prefix, StringComparison.Ordinal) ? previous[Prefix.Length..] : previous;
        if (Same(old, bin)) return;
        if (old != previous) Remove(old);
        var added = Add(bin);
        try { Files.Write(marker, Encoding.UTF8.GetBytes(added ? Prefix + bin : bin)); }
        catch
        {
            if (added) Remove(bin);
            throw;
        }
    }

    internal static void Unregister(string home)
    {
        var marker = Path.Combine(home, Marker);
        var registered = ReadMarker(marker);
        if (registered.StartsWith(Prefix, StringComparison.Ordinal)) Remove(registered[Prefix.Length..]);
        if (!Files.Delete(marker)) throw new IOException("The command PATH record is busy.");
    }

    internal static bool Found() => File.Exists(CommandPath) &&
        Entries(AgentRun.UserEnvironment().GetValueOrDefault("PATH") ?? "").Any(entry => Same(entry, Bin));

    private static bool Add(string folder)
    {
        using var key = Registry.CurrentUser.CreateSubKey(Key);
        var value = Read(key);
        if (Entries(value).Any(entry => Same(entry, folder))) return false;
        var kind = key.GetValueNames().Contains(Name, StringComparer.OrdinalIgnoreCase) ? key.GetValueKind(Name) : RegistryValueKind.ExpandString;
        key.SetValue(Name, value.Length == 0 ? folder : value.EndsWith(';') ? $"{value}{folder};" : $"{value};{folder}", kind);
        Tell();
        return true;
    }

    private static void Remove(string folder)
    {
        using var key = Registry.CurrentUser.OpenSubKey(Key, writable: true);
        if (key is null || Read(key) is not { Length: > 0 } value || !Entries(value).Any(entry => Same(entry, folder))) return;
        // Remove just our occurrence. Other tools can have added a second one since we last ran.
        var entries = Entries(value).ToList();
        entries.RemoveAt(entries.FindLastIndex(entry => Same(entry, folder)));
        var rest = string.Join(';', entries);
        if (rest.Length > 0) key.SetValue(Name, rest, key.GetValueKind(Name));
        else key.DeleteValue(Name);
        Tell();
    }

    private static string ReadMarker(string path) => Files.Read(path) is { } data ? Encoding.UTF8.GetString(data) : "";

    private static string Read(RegistryKey key) => key.GetValue(Name, "", RegistryValueOptions.DoNotExpandEnvironmentNames) as string ?? "";
    private static string[] Entries(string value) => value.Split(';');
    private static string Normal(string entry) => Path.TrimEndingDirectorySeparator(Environment.ExpandEnvironmentVariables(entry.Trim().Trim('"')));
    private static bool Same(string entry, string folder) => Normal(entry).Equals(Normal(folder), StringComparison.OrdinalIgnoreCase);

    // Explorer rereads PATH for terminals opened after this.
    private static void Tell() => SendMessageTimeout(0xffff, 0x1a, 0, "Environment", 2, 1000, out _);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint SendMessageTimeout(nint window, uint message, nint wParam, string lParam, uint flags, uint timeout, out nint result);
}
