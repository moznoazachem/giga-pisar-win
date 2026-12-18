// "Start with Windows" through the per-user Run key. No admin rights needed.

using Microsoft.Win32;

namespace GigaPisar.App;

public static class Autostart
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "GigaPisar";

    /// <summary>Portable builds never touch the Run key: the registry belongs to this computer, not the stick.</summary>
    public static bool Supported => !AppPaths.IsPortable;

    public static bool IsEnabled()
    {
        if (!Supported) return false;
        using var key = Registry.CurrentUser.OpenSubKey(RunKey);
        return key?.GetValue(ValueName) is string;
    }

    public static void Set(bool enabled)
    {
        if (!Supported) return;
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        if (key == null) return;
        if (enabled)
            key.SetValue(ValueName, $"\"{Environment.ProcessPath}\"");
        else
            key.DeleteValue(ValueName, throwOnMissingValue: false);
    }
}
