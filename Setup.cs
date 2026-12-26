using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using Otto.Native;

namespace Otto;

/// <summary>What stopped the install or the removal; the setup window has the words for each.</summary>
public enum SetupError { CannotWrite, DiskFull, StillOpen, NotInstalled }

public sealed class SetupException(SetupError error, Exception? inner = null) : Exception(error.ToString(), inner)
{
    public SetupError Error { get; } = error;
}

/// <summary>
/// Otto as a program of this PC: put in the folder the person chose, in the Start menu, in Windows' list of
/// installed apps, and taken out again from there. This user only, never an administrator.
/// OTTO_SETUP_TEST=folder: all of it in that folder and under a registry key of its own; the real Windows, the
/// real settings and a running Otto are not touched.
/// </summary>
public static class Setup
{
    public const string ExeName = "Otto.exe";
    private const string ListedKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\Otto";

    public static readonly string? Trial = Environment.GetEnvironmentVariable("OTTO_SETUP_TEST") is { Length: > 0 } t ? Path.GetFullPath(t) : null;
    /// <summary>The test's own corner of the registry.</summary>
    public static string TrialKey => $@"Software\OttoTest\{Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(Trial!.ToLowerInvariant())))[..16]}";
    public static string Key(string path) => Trial == null ? path : $@"{TrialKey}\{path}";

    /// <summary>Held by the running Otto, and what asks it to quit. A test has its own.</summary>
    public static readonly string InstanceName = @"Local\Otto.SingleInstance" + (Trial == null ? "" : ".Test" + TrialKey[^16..]);
    public static readonly string QuitName = @"Local\Otto.Quit" + (Trial == null ? "" : ".Test" + TrialKey[^16..]);

    // ---- where it is ----

    /// <summary>The folder Windows' list has for Otto, when Otto is really there.</summary>
    public static string? InstalledDir()
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(Key(ListedKey));
            return k?.GetValue("InstallLocation") is string { Length: > 0 } dir && File.Exists(Path.Combine(dir, ExeName)) ? dir : null;
        }
        catch { return null; }
    }

    private static bool Same(string a, string b)
        => string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(a)), Path.TrimEndingDirectorySeparator(Path.GetFullPath(b)), StringComparison.OrdinalIgnoreCase);

    private static bool IsInstalledExe() => InstalledDir() is { } dir && Same(Path.Combine(dir, ExeName), Updater.ExePath);
    private static bool IsNamedOtto => Path.GetFileName(Updater.ExePath).Equals(ExeName, StringComparison.OrdinalIgnoreCase);
    /// <summary>A build in bin\ has its dll beside it; a published exe never has.</summary>
    private static bool IsBuild => File.Exists(Path.Combine(Path.GetDirectoryName(Updater.ExePath)!, "Otto.dll"));

    /// <summary>
    /// Every normal start. An Otto that was already in use before it had an install (just updated, or started with
    /// Windows) is listed where it stands; an installed one that updated itself gets its new version number.
    /// </summary>
    public static void Follow(bool inUse)
    {
        try
        {
            if (IsInstalledExe())
            {
                using var k = Registry.CurrentUser.OpenSubKey(Key(ListedKey));
                if (k?.GetValue("DisplayVersion") as string != Updater.Current.ToString(3)) WriteDown(Path.GetDirectoryName(Updater.ExePath)!);
            }
            else if (inUse && InstalledDir() == null && IsNamedOtto && !IsBuild && !Log.IsPortable)
            {
                WriteDown(Path.GetDirectoryName(Updater.ExePath)!);
                WriteShortcut(Updater.ExePath);
                Log.Write("[setup] listed the Otto that was already here: " + Updater.ExePath);
            }
        }
        catch (Exception ex) { Log.Error("setup follow", ex); }
    }

    /// <summary>A copy somebody downloaded and opened: not the installed one, not a build, not the portable kind.</summary>
    public static bool Wanted() => !Log.IsPortable && !IsBuild && !IsInstalledExe() && !AutoStart.IsEnabled();

    /// <summary>Where the window proposes to put it: where Otto already is, else the folder Windows has for a user's own programs.</summary>
    public static string ProposedDir()
    {
        if (InstalledDir() is { } dir) return dir;
        if (AutoStart.RegisteredExe() is { } exe && Path.GetFileName(exe).Equals(ExeName, StringComparison.OrdinalIgnoreCase) && File.Exists(exe)) return Path.GetDirectoryName(exe)!;
        return Path.Combine(Trial ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Otto");
    }

    /// <summary>A picked folder gets one of Otto's own inside, so removing Otto never touches what else is there.</summary>
    public static string Inside(string picked)
        => Path.GetFileName(Path.TrimEndingDirectorySeparator(picked)).Equals("Otto", StringComparison.OrdinalIgnoreCase) ? picked : Path.Combine(picked, "Otto");

    // ---- in ----

    public static string Install(string dir)
    {
        string me = Updater.ExePath, exe = Path.Combine(dir, ExeName);
        string? before = InstalledDir();
        bool first = before == null && !File.Exists(Path.Combine(Log.Dir, "settings.json"));
        bool stopped = false;
        try
        {
            Directory.CreateDirectory(dir);
            if (!Same(exe, me))
            {
                // the new one is whole before the running one is stopped or replaced
                string fresh = Path.Combine(dir, $"new-{Environment.ProcessId}.exe");
                try
                {
                    File.Copy(me, fresh, overwrite: true);
                    stopped = StopRunning(exe, before);
                    if (File.Exists(exe)) { Updater.Swap(exe, fresh); TryDelete(exe + ".old"); }
                    else File.Move(fresh, exe);
                }
                catch { TryDelete(fresh); throw; }
            }
            else StopRunning(exe, before);

            WriteDown(dir);
            WriteShortcut(exe);
            // on for somebody new; who had Otto keeps their choice, with the right path
            if (first || AutoStart.RegisteredExe() != null) AutoStart.Write(exe);
            if (before != null && !Same(before, dir)) Sweep(before);
            Log.Write($"[setup] installed v{Updater.Current.ToString(3)} in {dir}");
            Start(exe, "--startup");
            return exe;
        }
        catch (Exception ex)
        {
            Log.Error("setup install", ex);
            if (stopped && File.Exists(exe)) try { Start(exe, "--startup"); } catch { }
            throw Told(ex);
        }
    }

    private static SetupException Told(Exception ex) => ex as SetupException
        ?? new SetupException((ex.HResult & 0xFFFF) is 0x70 or 0x27 ? SetupError.DiskFull : SetupError.CannotWrite, ex);

    public static void Start(string exe, params string[] args)
    {
        if (Trial != null) return;
        var psi = new ProcessStartInfo(exe) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(exe)! };
        foreach (var a in args) psi.ArgumentList.Add(a);
        Process.Start(psi)?.Dispose();
    }

    private static void WriteDown(string dir)
    {
        string exe = Path.Combine(dir, ExeName);
        using var k = Registry.CurrentUser.CreateSubKey(Key(ListedKey));
        k.SetValue("DisplayName", "Otto");
        k.SetValue("DisplayIcon", $"{exe},0");
        k.SetValue("DisplayVersion", Updater.Current.ToString(3));
        k.SetValue("Publisher", "Lerro Lab");
        k.SetValue("InstallLocation", dir);
        k.SetValue("UninstallString", $"\"{exe}\" --uninstall");
        k.SetValue("QuietUninstallString", $"\"{exe}\" --uninstall --quiet");
        k.SetValue("NoModify", 1, RegistryValueKind.DWord);
        k.SetValue("NoRepair", 1, RegistryValueKind.DWord);
        k.SetValue("EstimatedSize", (int)(new FileInfo(exe).Length / 1024), RegistryValueKind.DWord);
    }

    public static string ShortcutPath => Path.Combine(Trial ?? Environment.GetFolderPath(Environment.SpecialFolder.Programs), "Otto.lnk");

    private static void WriteShortcut(string exe)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(ShortcutPath)!);
        var link = (IShellLinkW)new ShellLink();
        try
        {
            link.SetPath(exe);
            link.SetWorkingDirectory(Path.GetDirectoryName(exe)!);
            link.SetDescription("Per-app volume");
            link.SetIconLocation(exe, 0);
            ((IPersistFile)link).Save(ShortcutPath, true);
        }
        finally { Marshal.FinalReleaseComObject(link); }
    }

    /// <summary>
    /// Asks the running Otto to quit (it gives boosted apps their volume back on the way out) and waits for it.
    /// True when there was one.
    /// </summary>
    private static bool StopRunning(string exe, string? before)
    {
        bool Runs()
        {
            if (Mutex.TryOpenExisting(InstanceName, out var m)) { m.Dispose(); return true; }
            bool any = false;
            foreach (var p in Process.GetProcessesByName("Otto"))
                using (p)
                {
                    try { any |= p.Id != Environment.ProcessId && p.MainModule?.FileName is { } f && (Same(f, exe) || before != null && Same(f, Path.Combine(before, ExeName))); }
                    catch { } // gone meanwhile, or somebody else's
                }
            return any;
        }
        if (!Runs()) return false;
        try { if (EventWaitHandle.TryOpenExisting(QuitName, out var quit)) using (quit) quit.Set(); }
        catch (UnauthorizedAccessException) { throw new SetupException(SetupError.StillOpen); } // runs as administrator
        for (var t = Stopwatch.StartNew(); Runs(); Thread.Sleep(150))
            if (t.Elapsed > TimeSpan.FromSeconds(12)) throw new SetupException(SetupError.StillOpen);
        return true;
    }

    // ---- out ----

    private static readonly Regex OwnFile = new(@"^(Otto\.exe(\.old)?|Otto\.update\.exe(\.part)?|new-\d+\.exe)$", RegexOptions.IgnoreCase);
    private static readonly Regex OwnRelease = new(@"^Otto-\d+\.\d+\.\d+-win-x64-(portable|needs-dotnet8)\.(exe|zip)$", RegexOptions.IgnoreCase);
    private static readonly string[] DataFiles = { "settings.json", "otto.log", "boost-routes.json", "fxsound-boost.json" };

    public static bool IsOwn(string name) => OwnFile.IsMatch(name);

    /// <summary>Only what Otto or its zip put there goes, and a folder only once it is empty.</summary>
    private static void Sweep(string dir)
    {
        try
        {
            foreach (var f in Directory.GetFiles(dir)) if (IsOwn(Path.GetFileName(f))) TryDelete(f);
            string readme = Path.Combine(dir, "README.md"), releases = Path.Combine(dir, "releases");
            if (File.Exists(readme) && File.ReadLines(readme).FirstOrDefault()?.Contains("docs/banner.svg\" alt=\"Otto\"") == true) TryDelete(readme);
            if (Directory.Exists(releases))
            {
                foreach (var f in Directory.GetFiles(releases)) if (OwnRelease.IsMatch(Path.GetFileName(f))) TryDelete(f);
                TryRemoveEmpty(releases);
            }
        }
        catch (Exception ex) { Log.Error("setup sweep", ex); }
        TryRemoveEmpty(dir);
    }

    private static void TryDelete(string path) { try { File.Delete(path); } catch { } }
    private static void TryRemoveEmpty(string dir) { try { Directory.Delete(dir, recursive: false); } catch { } }

    private static string? _finishDir;

    /// <summary>Takes Otto out of Windows. <paramref name="mine"/>: the person's settings, rules and log too.
    /// The exe itself cannot go while it runs: <see cref="Finish"/> does that on the way out.</summary>
    public static void Remove(bool mine)
    {
        string dir = InstalledDir() ?? throw new SetupException(SetupError.NotInstalled);
        try
        {
            StopRunning(Path.Combine(dir, ExeName), null);
            Log.Write($"[setup] removing Otto from {dir}, settings {(mine ? "too" : "kept")}");
            AutoStart.Remove();
            TryDelete(ShortcutPath);
            Registry.CurrentUser.DeleteSubKeyTree(Key(ListedKey), throwOnMissingSubKey: false);
        }
        catch (Exception ex) { Log.Error("setup remove", ex); throw Told(ex); }
        Log.Stop(); // it would write itself back
        if (mine)
        {
            foreach (var f in DataFiles) TryDelete(Path.Combine(Log.Dir, f));
            if (Log.IsPortable) TryDelete(Path.Combine(Log.Dir, "portable"));
            TryRemoveEmpty(Log.Dir);
            if (Trial == null)
            {
                TryDelete(Log.FallbackFile);
                // what Fader, its first name, left: a later install would bring those settings back
                string fader = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Fader");
                TryDelete(Path.Combine(fader, "settings.json"));
                TryDelete(Path.Combine(fader, "fader.log"));
                TryRemoveEmpty(fader);
            }
        }
        Sweep(dir);
        _finishDir = dir;
    }

    /// <summary>When the removal window closes: a hidden command line deletes the exe once this process is gone.
    /// Paths go through the environment, never into the line itself.</summary>
    public static void Finish()
    {
        if (_finishDir is not { } dir || InstalledDir() != null) return; // installed again meanwhile: it stays
        _finishDir = null;
        try
        {
            string exe = Path.Combine(dir, ExeName);
            // where .NET unpacks the libraries of a single-file exe
            string? unpackRoot = Environment.GetEnvironmentVariable("DOTNET_BUNDLE_EXTRACT_BASE_DIR") ?? (Trial == null ? Path.Combine(Path.GetTempPath(), ".net") : null);
            var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"))
            {
                UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetTempPath(),
                Arguments = "/d /v:off /c \"for /l %i in (1,1,60) do @(ping -n 2 127.0.0.1 >nul"
                          + " & if exist \"%OTTO_EXE%\" del /f /q \"%OTTO_EXE%\""
                          + " & if exist \"%OTTO_DIR%\" rmdir \"%OTTO_DIR%\""
                          + " & if exist \"%OTTO_UNPACKED%\" rmdir /s /q \"%OTTO_UNPACKED%\""
                          + " & if not exist \"%OTTO_EXE%\" if not exist \"%OTTO_UNPACKED%\" exit)\" >nul 2>nul",
            };
            psi.Environment["OTTO_EXE"] = exe;
            psi.Environment["OTTO_DIR"] = dir;
            psi.Environment["OTTO_UNPACKED"] = Path.Combine(unpackRoot ?? dir, "Otto");
            Process.Start(psi)?.Dispose();
        }
        catch { } // the exe stays behind, everything else is gone
    }

    [ComImport, Guid("00021401-0000-0000-C000-000000000046")]
    private class ShellLink { }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("000214F9-0000-0000-C000-000000000046")]
    private interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder file, int max, IntPtr findData, uint flags);
        void GetIDList(out IntPtr idl);
        void SetIDList(IntPtr idl);
        void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder name, int max);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string name);
        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder dir, int max);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string dir);
        void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder args, int max);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string args);
        void GetHotkey(out short hotkey);
        void SetHotkey(short hotkey);
        void GetShowCmd(out int show);
        void SetShowCmd(int show);
        void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder path, int max, out int icon);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string path, int icon);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string path, uint reserved);
        void Resolve(IntPtr hwnd, uint flags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string file);
    }
}
