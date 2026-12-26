using Microsoft.Win32;

namespace Otto.Native;

/// <summary>"Start with Windows" through the per-user Run key: set by the install for somebody new, then only by the switch.</summary>
public static class AutoStart
{
    private static readonly string RunKey = Setup.Key(@"Software\Microsoft\Windows\CurrentVersion\Run");
    /// <summary>Where Windows itself notes that the person switched a program off in the Task Manager.</summary>
    private static readonly string SwitchedKey = Setup.Key(@"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run");
    private const string ValueName = "Otto";
    private const string LegacyValueName = "Fader";

    private static string ExePath => Updater.ExePath;

    /// <summary>The exe Windows starts, whichever copy of Otto that is.</summary>
    public static string? RegisteredExe()
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(RunKey);
            return k?.GetValue(ValueName) is string s && s.Split('"') is { Length: > 2 } parts ? parts[1] : null;
        }
        catch { return null; }
    }

    private static bool SwitchedOff()
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(SwitchedKey);
            return k?.GetValue(ValueName) is byte[] { Length: > 0 } b && (b[0] & 1) == 1;
        }
        catch { return false; }
    }

    public static bool IsEnabled() => string.Equals(RegisteredExe(), ExePath, StringComparison.OrdinalIgnoreCase) && !SwitchedOff();

    /// <summary>The app was called Fader until 0.4.0: carry its Run entry over to the new name and path.</summary>
    public static void MigrateLegacy()
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
            if (k?.GetValue(LegacyValueName) is not string) return;
            k.DeleteValue(LegacyValueName, false);
            Write(ExePath);
            Log.Write("[autostart] migrated the Fader entry to Otto");
        }
        catch (Exception ex) { Log.Error("autostart migrate", ex); }
    }

    public static void Write(string exe)
    {
        using var k = Registry.CurrentUser.CreateSubKey(RunKey);
        k.SetValue(ValueName, $"\"{exe}\" --startup");
    }

    public static void Remove()
    {
        foreach (var key in new[] { RunKey, SwitchedKey })
        {
            using var k = Registry.CurrentUser.OpenSubKey(key, writable: true);
            k?.DeleteValue(ValueName, false);
        }
    }

    public static void Set(bool enabled)
    {
        try
        {
            Remove();
            if (enabled) Write(ExePath);
            Log.Write($"[autostart] {(enabled ? "enabled" : "disabled")}");
        }
        catch (Exception ex) { Log.Error("autostart", ex); }
    }
}
