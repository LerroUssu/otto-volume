using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using Otto.Native;
using Otto.UI;

namespace Otto;

/// <summary>
/// `Otto.exe --setup-selftest out.json` with OTTO_SETUP_TEST=folder: installs, moves and removes Otto in that folder
/// by pressing the setup window's own buttons, and draws the window in light and dark (pictures beside out.json).
/// The window is never shown and the real Windows is not touched.
/// </summary>
public static class SetupSelfTest
{
    public static int Run(string outPath)
    {
        if (Setup.Trial == null) { File.WriteAllText(outPath, "{\"failures\":1,\"error\":\"set OTTO_SETUP_TEST to a folder first\"}"); return 1; }
        string root = Setup.Trial, pictures = Path.GetDirectoryName(Path.GetFullPath(outPath))!;
        var report = new Dictionary<string, object?>();
        int failures = 0;
        void Check(string name, bool ok, object? info = null) { report[name] = ok ? "ok" : new { failed = true, info }; if (!ok) failures++; }

        const string listed = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\Otto";
        string? Listed(string name) { using var k = Registry.CurrentUser.OpenSubKey(Setup.Key(listed)); return k?.GetValue(name)?.ToString(); }
        SetupWindow Press(SetupWindow w, string button, string? picture = null)
        {
            ((Button)w.FindName(button)).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            if (picture != null) Draw(w, picture);
            for (var t = System.Diagnostics.Stopwatch.StartNew(); !w.IsDone && ((TextBlock)w.FindName("ErrorText")).Visibility != Visibility.Visible && t.Elapsed.TotalSeconds < 20;) Pump();
            return w;
        }
        void Draw(SetupWindow w, string name)
        {
            foreach (bool dark in new[] { false, true })
            {
                w.Dress(dark);
                var body = (FrameworkElement)w.Content;
                body.Measure(new Size(w.Width, w.Height));
                body.Arrange(new Rect(0, 0, w.Width, w.Height));
                Pump();
                body.UpdateLayout();
                var bmp = new RenderTargetBitmap((int)w.Width * 2, (int)w.Height * 2, 192, 192, PixelFormats.Pbgra32);
                bmp.Render(body);
                var png = new PngBitmapEncoder();
                png.Frames.Add(BitmapFrame.Create(bmp));
                using var f = File.Create(Path.Combine(pictures, $"{name}-{(dark ? "dark" : "light")}.png"));
                png.Save(f);
            }
        }

        try
        {
            Check("wanted", Setup.Wanted() && Setup.InstalledDir() == null);
            Check("proposed", Setup.ProposedDir() == Path.Combine(root, "Programs", "Otto"), Setup.ProposedDir());
            Check("inside", Setup.Inside(@"D:\Apps") == @"D:\Apps\Otto" && Setup.Inside(@"D:\otto") == @"D:\otto" && Setup.Inside(@"D:\") == @"D:\Otto");
            Check("ownFiles", new[] { "Otto.exe", "otto.exe.old", "Otto.update.exe", "Otto.update.exe.part", "new-12.exe" }.All(Setup.IsOwn)
                && !new[] { "Ottoman.exe", "Otto.exe.txt", "new-photo.exe", "settings.json", "portable" }.Any(Setup.IsOwn));

            // a folder nobody may write in: the window says so, nothing is left
            string blocked = Path.Combine(root, "a file"); File.WriteAllText(blocked, "x");
            var no = new SetupWindow(remove: false); no.Choose(blocked); Press(no, "InstallButton"); Draw(no, "install-error");
            Check("refused", !no.IsDone && Setup.InstalledDir() == null && !File.Exists(Setup.ShortcutPath));

            // in, for somebody new
            string first = Path.Combine(root, "my apps & 100%", "Otto"), exe = Path.Combine(first, Setup.ExeName);
            var w = new SetupWindow(remove: false); Draw(w, "install"); w.Choose(Path.GetDirectoryName(first)!); Press(w, "InstallButton", "install-busy"); Draw(w, "install-done");
            Check("installed", w.IsDone && Setup.InstalledDir() == first && new FileInfo(exe).Length == new FileInfo(Updater.ExePath).Length, Setup.InstalledDir());
            Check("listed", Listed("UninstallString") == $"\"{exe}\" --uninstall" && Listed("DisplayVersion") == Updater.Current.ToString(3) && Listed("DisplayName") == "Otto" && int.Parse(Listed("EstimatedSize")!) > 100);
            Check("shortcut", File.Exists(Setup.ShortcutPath));
            Check("startsWithWindows", AutoStart.RegisteredExe() == exe, AutoStart.RegisteredExe());
            Check("nothingLeftAside", Directory.GetFileSystemEntries(first).Length == 1, Directory.GetFileSystemEntries(first));

            // again over itself, by somebody who has settings and switched the start off: both stay as they were
            Directory.CreateDirectory(Log.Dir);
            string settings = Path.Combine(Log.Dir, "settings.json"); File.WriteAllText(settings, "{\"ScrollStep\":5}");
            AutoStart.Remove();
            Setup.Install(first);
            Check("choicesKept", AutoStart.RegisteredExe() == null && File.ReadAllText(settings) == "{\"ScrollStep\":5}");

            // to another folder: the old one goes, the start with Windows follows
            AutoStart.Write(exe);
            string second = Path.Combine(root, "other", "Otto"), exe2 = Path.Combine(second, Setup.ExeName);
            Setup.Install(second);
            Check("moved", !Directory.Exists(first) && Setup.InstalledDir() == second && AutoStart.RegisteredExe() == exe2);

            // over a running Otto: it is asked to quit and gone before its exe is replaced
            using (var up = new ManualResetEventSlim())
            {
                bool asked = false;
                var running = new Thread(() =>
                {
                    using var one = new Mutex(true, Setup.InstanceName);
                    using var quit = new EventWaitHandle(false, EventResetMode.AutoReset, Setup.QuitName);
                    up.Set();
                    asked = quit.WaitOne(10000);
                    Thread.Sleep(400); // what a real one needs to leave
                    one.ReleaseMutex();
                });
                running.Start(); up.Wait();
                Setup.Install(second);
                Check("runningStopped", asked && running.Join(1000) && File.Exists(exe2) && !File.Exists(exe2 + ".old"));
            }

            // out, settings kept; a file of the person and its folder stay, Otto's zip and old downloads go
            File.WriteAllText(Path.Combine(second, "mine.txt"), "x");
            File.WriteAllText(Path.Combine(second, "README.md"), "# not Otto's");
            Directory.CreateDirectory(Path.Combine(second, "releases")); File.WriteAllText(Path.Combine(second, "releases", "Otto-0.6.3-win-x64-portable.zip"), "x");
            var r = new SetupWindow(remove: true); Draw(r, "remove"); Press(r, "RemoveButton"); Draw(r, "remove-done");
            Check("removed", r.IsDone && Setup.InstalledDir() == null && !File.Exists(exe2) && !File.Exists(Setup.ShortcutPath) && AutoStart.RegisteredExe() == null && Listed("DisplayName") == null);
            Check("othersKept", File.Exists(Path.Combine(second, "mine.txt")) && File.Exists(Path.Combine(second, "README.md")) && !Directory.Exists(Path.Combine(second, "releases")) && File.Exists(settings));

            // and with the settings
            Setup.Install(second);
            var all = new SetupWindow(remove: true); ((CheckBox)all.FindName("MineCheck")).IsChecked = true; Press(all, "RemoveButton");
            Check("settingsRemoved", all.IsDone && !Directory.Exists(Log.Dir), Directory.Exists(Log.Dir) ? Directory.GetFiles(Log.Dir) : null);

            var gone = new SetupWindow(remove: true); Draw(gone, "remove-nothing");
            Check("notInstalled", ((TextBlock)gone.FindName("ErrorText")).Visibility == Visibility.Visible && ((Button)gone.FindName("DoneButton")).Visibility == Visibility.Visible);

            // an Otto from before the install existed is listed where it stands
            AutoStart.Write(Updater.ExePath);
            Setup.Follow(inUse: true);
            bool named = Path.GetFileName(Updater.ExePath).Equals(Setup.ExeName, StringComparison.OrdinalIgnoreCase);
            Check("adopted", named == (Setup.InstalledDir() != null) && named == File.Exists(Setup.ShortcutPath) && !Setup.Wanted(), new { named, dir = Setup.InstalledDir() });
        }
        catch (Exception ex) { failures++; report["exception"] = ex.ToString(); }
        finally { try { Registry.CurrentUser.DeleteSubKeyTree(Setup.TrialKey, false); } catch { } }

        report["failures"] = failures;
        File.WriteAllText(outPath, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
        return failures == 0 ? 0 : 1;
    }

    private static void Pump()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => frame.Continue = false);
        Dispatcher.PushFrame(frame);
    }
}
