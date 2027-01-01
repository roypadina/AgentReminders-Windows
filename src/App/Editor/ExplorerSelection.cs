using System.IO;
using System.Runtime.InteropServices;

namespace AgentReminders.App;

internal static class ExplorerSelection
{
    private const uint FolderAttribute = 0x20000000; // SFGAO_FOLDER

    internal static bool SelectFolder(string raw, string home)
    {
        if (!OperatingSystem.IsWindows()) return false;
        string path;
        try { path = LaunchPlanner.Directory(raw, home); }
        catch (Exception error) when (error is LaunchError or ArgumentException or IOException or UnauthorizedAccessException) { return false; }
        // The shell gets the parent and the folder's child ID. It selects the child without activating it.
        if (SHParseDisplayName(path, 0, out var folder, FolderAttribute, out var attributes) < 0) return false;
        try
        {
            if ((attributes & FolderAttribute) == 0) return false;
            var container = ILClone(folder);
            if (container == 0) return false;
            try
            {
                return ILRemoveLastID(container) && SHOpenFolderAndSelectItems(container, 1, [ILFindLastID(folder)], 0) >= 0;
            }
            finally { ILFree(container); }
        }
        finally { Marshal.FreeCoTaskMem(folder); }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int SHParseDisplayName(string name, nint binding, out nint item, uint flags, out uint attributes);

    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern nint ILClone(nint item);

    [DllImport("shell32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ILRemoveLastID(nint item);

    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern void ILFree(nint item);

    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern nint ILFindLastID(nint item);

    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern int SHOpenFolderAndSelectItems(nint folder, uint count, nint[] children, uint flags);
}
