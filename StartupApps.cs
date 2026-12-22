using System.Security;
using Microsoft.Win32;

namespace DesktopIconHider;

// The app's entry in the Startup Apps list of Windows, and the switch that Settings and
// Task Manager show for it. The installer writes the entry and leaves the switch alone.
internal static class StartupApps
{
    private const string Name = "Desktop Icon Hider";
    internal static string Root = @"Software\Microsoft\Windows\CurrentVersion"; // tests
    private static string Entries => Root + @"\Run";
    private static string Switches => Root + @"\Explorer\StartupApproved\Run";

    internal static bool Enabled
    {
        get
        {
            try
            {
                using RegistryKey? switches = Registry.CurrentUser.OpenSubKey(Switches);
                // An odd first byte means off. Without a value the entry was never switched off.
                return HasEntry() && !(switches?.GetValue(Name) is byte[] { Length: > 0 } state && (state[0] & 1) != 0);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or SecurityException)
            {
                return false;
            }
        }
    }

    internal static bool Set(bool enabled)
    {
        try
        {
            // A portable copy has no entry yet. An installed copy keeps the installer's.
            if (enabled && !HasEntry())
            {
                using RegistryKey entries = Registry.CurrentUser.CreateSubKey(Entries);
                entries.SetValue(Name, $"\"{Environment.ProcessPath}\"");
            }
            // As Windows writes it: the state, and when it was switched off.
            var state = new byte[12];
            state[0] = (byte)(enabled ? 2 : 3);
            if (!enabled)
                BitConverter.GetBytes(DateTime.UtcNow.ToFileTimeUtc()).CopyTo(state, 4);
            using RegistryKey switches = Registry.CurrentUser.CreateSubKey(Switches);
            switches.SetValue(Name, state, RegistryValueKind.Binary);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or SecurityException)
        {
            return false;
        }
    }

    // An entry for a copy that is gone starts nothing.
    private static bool HasEntry()
    {
        using RegistryKey? entries = Registry.CurrentUser.OpenSubKey(Entries);
        return entries?.GetValue(Name) is string command && File.Exists(command.Trim('"'));
    }
}
