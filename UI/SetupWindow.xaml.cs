using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;

namespace Otto.UI;

/// <summary>Install Otto, or remove it. The work is in <see cref="Setup"/>.</summary>
public partial class SetupWindow : Window
{
    private readonly bool _remove;
    private string _dir = "";
    private string? _exe;
    private bool _busy, _done;
    private SetupError? _error;

    public SetupWindow(bool remove)
    {
        InitializeComponent();
        _remove = remove;
        Dress(WindowsIsDark());
        if (remove) { if (Setup.InstalledDir() == null) _error = SetupError.NotInstalled; }
        else _dir = Setup.ProposedDir();
        InstallButton.IsDefault = !remove; // removing always takes a real choice
        FolderText.SizeChanged += (_, _) => FitFolder();
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) TryClose(); };
        Closing += (_, e) => e.Cancel = _busy;
        Paint();
    }

    /// <summary>True once the removal or the install went through.</summary>
    public bool IsDone => _done;

    private static bool WindowsIsDark()
    {
        try { return Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 1) is 0; }
        catch { return false; }
    }

    public void Dress(bool dark)
    {
        void Set(string key, string color) => Resources[key] = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color));
        Set("SuBack", dark ? "#121617" : "#F7F9F8");
        Set("SuLine", dark ? "#22FFFFFF" : "#1A0C1011");
        Set("SuText", dark ? "#F2F5F4" : "#131A19");
        Set("SuDim", dark ? "#8C979A" : "#5E6B69");
        Set("SuField", dark ? "#16FFFFFF" : "#120C1011");
        Set("SuAccent", "#2A7F52");
        Set("SuRed", "#C93A40");
        Set("SuRedText", dark ? "#F0777B" : "#B52D33");
    }

    private void Paint()
    {
        TitleText.Text = Title = _done ? (_remove ? "Otto is gone" : "Otto is ready") : _remove ? "Remove Otto" : "Install Otto";
        ErrorText.Text = _error switch
        {
            SetupError.CannotWrite when _remove => "Windows did not let Otto be removed",
            SetupError.CannotWrite => "Windows does not let Otto into this folder",
            SetupError.DiskFull => "There is not enough room on this disk",
            SetupError.StillOpen => "Otto is still running. Quit it first",
            SetupError.NotInstalled => "Otto is not installed on this PC",
            _ => "",
        };
        static Visibility If(bool b) => b ? Visibility.Visible : Visibility.Collapsed;
        bool nothing = _remove && _error == SetupError.NotInstalled;
        ErrorText.Visibility = If(_error != null);
        InstallPanel.Visibility = If(!_remove && !_done);
        RemovePanel.Visibility = If(_remove && !_done && !nothing);
        OpenButton.Visibility = If(!_remove && _done);
        DoneButton.Visibility = If(_remove && _done || nothing);
        InstallButton.Content = _busy ? "Installing…" : "Install";
        RemoveButton.Content = _busy ? "Removing…" : "Remove";
        InstallButton.IsEnabled = ChangeButton.IsEnabled = RemoveButton.IsEnabled = CancelButton.IsEnabled = MineCheck.IsEnabled = CloseX.IsEnabled = !_busy;
        OpenButton.IsDefault = _done && !_remove;
        FitFolder();
    }

    /// <summary>A long folder loses its middle, never its end.</summary>
    private void FitFolder()
    {
        FolderText.ToolTip = _dir;
        double room = FolderText.ActualWidth;
        FolderText.Text = _dir;
        if (room <= 0) return;
        double Width(string s) => new FormattedText(s, System.Globalization.CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
            new Typeface(FontFamily, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal), FolderText.FontSize, Brushes.Black, 1).WidthIncludingTrailingWhitespace;
        string root = Path.GetPathRoot(_dir) ?? "";
        string rest = _dir[root.Length..];
        while (Width(FolderText.Text) > room && rest.IndexOf('\\') is >= 0 and var cut) { rest = rest[(cut + 1)..]; FolderText.Text = $@"{root}…\{rest}"; }
        FolderText.TextTrimming = TextTrimming.CharacterEllipsis;
    }

    private async Task Run(Action work)
    {
        if (_busy || _done) return;
        _busy = true; _error = null; Paint();
        try { await RunSta(work); _done = true; }
        catch (SetupException ex) { _error = ex.Error; }
        catch (Exception ex) { Log.Error("setup", ex); _error = SetupError.CannotWrite; }
        _busy = false; Paint();
    }

    /// <summary>Off the window's thread, on one the shell's shortcut object accepts.</summary>
    private static Task RunSta(Action work)
    {
        var done = new TaskCompletionSource();
        var t = new Thread(() => { try { work(); done.SetResult(); } catch (Exception ex) { done.SetException(ex); } }) { IsBackground = false, Name = "Otto.Setup" };
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        return done.Task;
    }

    public void Choose(string picked) { _dir = Setup.Inside(picked); _error = null; Paint(); }

    private void Change_Click(object sender, RoutedEventArgs e)
    {
        string? from = _dir;
        while (from != null && !Directory.Exists(from)) from = Path.GetDirectoryName(from);
        var dialog = new OpenFolderDialog { Title = "Install Otto in", InitialDirectory = from ?? "" };
        if (dialog.ShowDialog(this) == true) Choose(dialog.FolderName);
    }

    private void Install_Click(object sender, RoutedEventArgs e) => _ = Run(() => _exe = Setup.Install(_dir));

    private void Remove_Click(object sender, RoutedEventArgs e)
    {
        bool mine = MineCheck.IsChecked == true;
        _ = Run(() => Setup.Remove(mine));
    }

    private void Open_Click(object sender, RoutedEventArgs e)
    {
        try { Setup.Start(_exe!); } catch (Exception ex) { Log.Error("setup open", ex); }
        Close();
    }

    private void TryClose() { if (!_busy) Close(); }
    private void Close_Click(object sender, RoutedEventArgs e) => TryClose();
    private void Minimise_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void Panel_MouseDown(object sender, MouseButtonEventArgs e) { if (e.ButtonState == MouseButtonState.Pressed) { try { DragMove(); } catch { } } }
}
