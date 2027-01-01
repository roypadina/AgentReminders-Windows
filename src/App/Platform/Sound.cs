using System.Runtime.InteropServices;

namespace AgentReminders.App;

internal static class Sound
{
    /// <summary>Play the user's Windows notification sound once, at the system sounds volume.</summary>
    internal static void Notification()
    {
        const uint async = 0x1, silentWhenMissing = 0x2, alias = 0x10000, systemSounds = 0x200000;
        PlaySound("Notification.Default", 0, async | silentWhenMissing | alias | systemSounds);
    }

    [DllImport("winmm.dll", EntryPoint = "PlaySoundW", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PlaySound(string name, nint module, uint flags);
}
