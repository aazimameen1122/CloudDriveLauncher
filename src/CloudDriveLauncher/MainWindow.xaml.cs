using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using CloudDriveLauncher.Services;
using Microsoft.Win32;

namespace CloudDriveLauncher;

public partial class MainWindow : Window
{
    private readonly AppSettings _settings;
    private readonly RcloneService _rclone = new();
    private readonly string? _rclonePath;

    public MainWindow()
    {
        InitializeComponent();
        _settings = SettingsStore.Load();
        _rclonePath = RcloneService.FindRclone();
        _rclone.Output += line => Dispatcher.Invoke(() => OnRcloneOutput(line));

        LoadIntoUi();
        RefreshStatus();
        Log(_rclonePath == null
            ? "rclone.exe not found. Put it in a 'tools' folder beside this app, or install rclone and add it to PATH."
            : $"rclone found: {_rclonePath}");

        if (_settings.AutoMount && _rclone.HasAccount)
            Loaded += (_, _) => Mount();
    }

    private void LoadIntoUi()
    {
        for (var c = 'D'; c <= 'Z'; c++)
            DriveLetterBox.Items.Add($"{c}:");
        DriveLetterBox.SelectedItem = _settings.DriveLetter;
        if (DriveLetterBox.SelectedIndex < 0) DriveLetterBox.SelectedItem = "X:";

        CacheSizeBox.SelectedItem = CacheSizeBox.Items
            .OfType<ComboBoxItem>()
            .FirstOrDefault(i => (string)i.Content == _settings.CacheSize)
            ?? CacheSizeBox.Items[2];

        CachePathBox.Text = _settings.CachePath;
        ClientIdBox.Text = _settings.ClientId;
        if (!string.IsNullOrEmpty(_settings.GetClientSecret()))
            ClientSecretBox.Password = _settings.GetClientSecret();
        AutoMountCheck.IsChecked = _settings.AutoMount;
        StartupCheck.IsChecked = _settings.RunAtStartup;
        DriveLetterText.Text = _settings.DriveLetter;
    }

    private void SaveFromUi()
    {
        _settings.DriveLetter = (string)(DriveLetterBox.SelectedItem ?? "X:");
        _settings.CacheSize = (string)((ComboBoxItem?)CacheSizeBox.SelectedItem)?.Content! ?? "20G";
        _settings.CachePath = string.IsNullOrWhiteSpace(CachePathBox.Text)
            ? SettingsStore.DefaultCachePath
            : CachePathBox.Text.Trim();
        _settings.ClientId = ClientIdBox.Text.Trim();
        _settings.SetClientSecret(ClientSecretBox.Password);
        _settings.AutoMount = AutoMountCheck.IsChecked == true;
        _settings.RunAtStartup = StartupCheck.IsChecked == true;
        SettingsStore.Save(_settings);
        ApplyStartupSetting(_settings.RunAtStartup);
        DriveLetterText.Text = _settings.DriveLetter;
    }

    private static void ApplyStartupSetting(bool enabled)
    {
        using var key = Registry.CurrentUser.OpenSubKey(
            @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run", writable: true);
        if (key == null) return;
        if (enabled)
            key.SetValue("CloudDriveLauncher", $"\"{Environment.ProcessPath}\"");
        else
            key.DeleteValue("CloudDriveLauncher", throwOnMissingValue: false);
    }

    private void RefreshStatus()
    {
        var winFsp = RcloneService.IsWinFspInstalled();
        WinFspText.Text = winFsp
            ? "WinFsp driver: installed."
            : "WinFsp driver is not installed. Mounting needs it — it is a small, signed driver from winfsp.dev.";
        WinFspButton.Visibility = winFsp ? Visibility.Collapsed : Visibility.Visible;

        AccountText.Text = _rclone.HasAccount
            ? "A Google account is connected on this PC."
            : "No account connected yet.";
        ConnectButton.Content = _rclone.HasAccount
            ? "Reconnect / change account"
            : "Connect Google account";

        if (_rclone.IsMounted)
        {
            StatusDot.Fill = (Brush)FindResource("Accent");
            StatusText.Text = $"Mounted as {_settings.DriveLetter}";
            StatusDetail.Text = "Your Google Drive is ready in This PC. Files you delete go to Drive trash.";
            MountButton.Content = "Unmount drive";
            OpenDriveButton.IsEnabled = true;
        }
        else if (_rclonePath == null)
        {
            StatusDot.Fill = (Brush)FindResource("Danger");
            StatusText.Text = "rclone is missing";
            StatusDetail.Text = "This app uses rclone to talk to Google Drive. Add rclone.exe in a 'tools' folder beside the app.";
            MountButton.Content = "Mount drive";
            OpenDriveButton.IsEnabled = false;
        }
        else if (!_rclone.HasAccount)
        {
            StatusDot.Fill = (Brush)FindResource("Warn");
            StatusText.Text = "Not connected";
            StatusDetail.Text = "Connect your Google account, then mount the drive.";
            MountButton.Content = "Mount drive";
            OpenDriveButton.IsEnabled = false;
        }
        else if (!winFsp)
        {
            StatusDot.Fill = (Brush)FindResource("Warn");
            StatusText.Text = "WinFsp driver needed";
            StatusDetail.Text = "Install the WinFsp driver once, then mount.";
            MountButton.Content = "Mount drive";
            OpenDriveButton.IsEnabled = false;
        }
        else
        {
            StatusDot.Fill = (Brush)FindResource("Warn");
            StatusText.Text = "Ready to mount";
            StatusDetail.Text = $"Google Drive will appear as {_settings.DriveLetter} in This PC.";
            MountButton.Content = "Mount drive";
            OpenDriveButton.IsEnabled = false;
        }
    }

    private async void ConnectButton_Click(object sender, RoutedEventArgs e)
    {
        if (_rclonePath == null)
        {
            MessageBox.Show("rclone.exe was not found, so sign-in cannot start.",
                "Cloud Drive Launcher", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        SaveFromUi();
        ConnectButton.IsEnabled = false;
        StatusText.Text = "Waiting for Google sign-in";
        StatusDetail.Text = "Finish signing in in your browser, then come back here.";
        Log("Opening Google sign-in in your browser...");

        var ok = await _rclone.ConnectAccountAsync(_rclonePath, _settings);
        ConnectButton.IsEnabled = true;
        Log(ok ? "Account connected." : "Sign-in did not complete.");
        RefreshStatus();
    }

    private void MountButton_Click(object sender, RoutedEventArgs e)
    {
        if (_rclone.IsMounted)
        {
            _rclone.Unmount();
            SyncText.Text = "";
            Log("Unmounting. Only this app's drive was stopped.");
            RefreshStatus();
            return;
        }
        Mount();
    }

    private void Mount()
    {
        SaveFromUi();
        if (_rclonePath == null || !_rclone.HasAccount || !RcloneService.IsWinFspInstalled())
        {
            RefreshStatus();
            return;
        }

        if (Directory.Exists(_settings.DriveLetter + "\\"))
        {
            MessageBox.Show($"{_settings.DriveLetter} is already in use. Pick another drive letter.",
                "Cloud Drive Launcher", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        Log($"Mounting Google Drive as {_settings.DriveLetter} (cache {_settings.CacheSize} at {_settings.CachePath})...");
        if (_rclone.Mount(_rclonePath, _settings))
        {
            // rclone needs a moment before the letter appears in Explorer.
            var timer = new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromSeconds(2)
            };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                RefreshStatus();
            };
            timer.Start();
        }
        RefreshStatus();
    }

    private void OpenDriveButton_Click(object sender, RoutedEventArgs e) =>
        Process.Start(new ProcessStartInfo
        {
            FileName = _settings.DriveLetter + "\\",
            UseShellExecute = true
        });

    private void BrowseCache_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "Choose the cache folder" };
        if (dialog.ShowDialog() == true)
            CachePathBox.Text = dialog.FolderName;
    }

    private void WinFspButton_Click(object sender, RoutedEventArgs e) =>
        Process.Start(new ProcessStartInfo
        {
            FileName = "https://winfsp.dev/rel/",
            UseShellExecute = true
        });

    private void OnRcloneOutput(string line)
    {
        Log(line);
        if (line.Contains("Transferred:", StringComparison.OrdinalIgnoreCase))
            SyncText.Text = line.Trim();
        if (!_rclone.IsMounted)
            RefreshStatus();
    }

    private void Log(string message)
    {
        LogBox.AppendText($"[{DateTime.Now:HH:mm:ss}] {message}{Environment.NewLine}");
        LogBox.ScrollToEnd();
    }

    protected override void OnClosed(EventArgs e)
    {
        SaveFromUi();
        _rclone.Unmount();
        base.OnClosed(e);
    }
}
