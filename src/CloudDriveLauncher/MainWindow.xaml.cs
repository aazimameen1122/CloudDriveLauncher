using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using CloudDriveLauncher.Services;
using Hardcodet.Wpf.TaskbarNotification;
using Microsoft.Win32;

namespace CloudDriveLauncher;

public partial class MainWindow : Window
{
    private const string CurrentVersion = "4.0.0";
    private readonly AppSettings _settings;
    private readonly RcloneService _rclone = new();
    private readonly string? _rclonePath;
    private readonly DispatcherTimer _backupTimer = new();
    private TaskbarIcon? _trayIcon;
    private bool _loading = true;
    private bool _exiting;
    private bool _backupRunning;
    private string? _updateUrl;
    private readonly Dictionary<string, TelegramDriveService> _telegram = new();

    private TelegramDriveService GetTelegram(DriveProfile profile)
    {
        if (!_telegram.TryGetValue(profile.Id, out var service))
        {
            service = new TelegramDriveService(profile);
            service.Output += line => Dispatcher.Invoke(() => Log(profile, line));
            _telegram[profile.Id] = service;
        }
        return service;
    }

    private bool HasAccount(DriveProfile profile) =>
        profile.Provider == CloudProvider.Telegram
            ? GetTelegram(profile).IsConnected || GetTelegram(profile).HasSavedSession()
            : _rclone.HasAccount(profile);

    private DriveProfile Selected =>
        _settings.Profiles.FirstOrDefault(p => p.Id == _settings.SelectedProfileId)
        ?? _settings.Profiles[0];

    public MainWindow()
    {
        InitializeComponent();
        _settings = SettingsStore.Load();
        _rclonePath = RcloneService.FindRclone();

        _rclone.Output += (id, line) => Dispatcher.Invoke(() => OnRcloneOutput(id, line));
        _rclone.MountExited += (id, wanted) => Dispatcher.Invoke(() => OnMountExited(id, wanted));
        _rclone.TransferFinished += id => Dispatcher.Invoke(() =>
        {
            var profile = _settings.Profiles.FirstOrDefault(p => p.Id == id);
            if (profile != null)
                Notify("Sync finished", $"{profile.Name} ({profile.DriveLetter}) is up to date.");
            RefreshStatus();
        });

        for (var c = 'D'; c <= 'Z'; c++)
            DriveLetterBox.Items.Add($"{c}:");

        ApplyTheme(_settings.DarkMode);
        DarkModeCheck.IsChecked = _settings.DarkMode;
        StartupCheck.IsChecked = _settings.RunAtStartup;
        TrayCheck.IsChecked = _settings.MinimizeToTray;
        RefreshProfileList();
        LoadProfileIntoUi(Selected);
        LoadBackupIntoUi();
        _loading = false;

        SetupTrayIcon();
        RefreshStatus();
        Log(_rclonePath == null
            ? "rclone.exe not found. Put it in a 'tools' folder beside this app, or install rclone and add it to PATH."
            : $"rclone found: {_rclonePath}");

        _backupTimer.Tick += async (_, _) => await RunBackupAsync(manual: false);
        RestartBackupTimer();

        Loaded += async (_, _) =>
        {
            foreach (var profile in _settings.Profiles.Where(p => p.AutoMount))
                Mount(profile);
            await RefreshAccountInfoAsync();
            await CheckForUpdateAsync();
        };
    }

    // ------------------------------------------------------------- theme

    private void ApplyTheme(bool dark)
    {
        void Set(string key, string hex) =>
            ((SolidColorBrush)FindResource(key)).Color =
                (Color)ColorConverter.ConvertFromString(hex);

        if (dark)
        {
            Set("Ink", "#E8EFEA");
            Set("Muted", "#9DB3A8");
            Set("Surface", "#101613");
            Set("Card", "#1A211D");
            Set("Line", "#2C3831");
        }
        else
        {
            Set("Ink", "#14201C");
            Set("Muted", "#5B6B64");
            Set("Surface", "#F4F6F5");
            Set("Card", "#FFFFFF");
            Set("Line", "#DCE3DF");
        }
    }

    private void DarkModeCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _settings.DarkMode = DarkModeCheck.IsChecked == true;
        ApplyTheme(_settings.DarkMode);
        SettingsStore.Save(_settings);
    }

    // ------------------------------------------------------------- tray

    private void SetupTrayIcon()
    {
        var menu = new ContextMenu();
        var open = new MenuItem { Header = "Open Cloud Drive Launcher" };
        open.Click += (_, _) => ShowWindow();
        var mountAll = new MenuItem { Header = "Mount all drives" };
        mountAll.Click += (_, _) =>
        {
            foreach (var profile in _settings.Profiles) Mount(profile);
        };
        var unmountAll = new MenuItem { Header = "Unmount all drives" };
        unmountAll.Click += (_, _) =>
        {
            if (ConfirmStopTransfers("unmount all drives"))
            {
                _rclone.UnmountAll();
                RefreshStatus();
            }
        };
        var exit = new MenuItem { Header = "Exit" };
        exit.Click += (_, _) => ExitApp();
        menu.Items.Add(open);
        menu.Items.Add(new Separator());
        menu.Items.Add(mountAll);
        menu.Items.Add(unmountAll);
        menu.Items.Add(new Separator());
        menu.Items.Add(exit);

        _trayIcon = new TaskbarIcon
        {
            ToolTipText = "Cloud Drive Launcher",
            ContextMenu = menu,
        };
        try
        {
            if (Environment.ProcessPath != null)
                _trayIcon.Icon = System.Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath);
        }
        catch { /* tray still works without a custom icon */ }
        _trayIcon.TrayMouseDoubleClick += (_, _) => ShowWindow();
    }

    private void ShowWindow()
    {
        Show();
        WindowState = WindowState.Normal;
        Activate();
    }

    private void Notify(string title, string message)
    {
        try { _trayIcon?.ShowBalloonTip(title, message, BalloonIcon.Info); }
        catch { /* notifications are best-effort */ }
    }

    private bool ConfirmStopTransfers(string action)
    {
        if (!_rclone.AnyTransferring) return true;
        var result = MessageBox.Show(
            $"Files are still uploading or downloading. If you {action} now, " +
            "a file can be left incomplete.\n\nContinue anyway?",
            "Cloud Drive Launcher", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        return result == MessageBoxResult.Yes;
    }

    private void ExitApp()
    {
        if (!ConfirmStopTransfers("exit")) return;
        _exiting = true;
        SaveAll();
        _rclone.UnmountAll();
        _trayIcon?.Dispose();
        Application.Current.Shutdown();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (_exiting) return;
        SaveAll();

        if (TrayCheck.IsChecked == true)
        {
            // Keep drives mounted in the tray.
            e.Cancel = true;
            Hide();
            Notify("Still running",
                "Drives stay mounted. Right-click the tray icon to exit fully.");
            return;
        }

        if (!ConfirmStopTransfers("close the app"))
        {
            e.Cancel = true;
            return;
        }

        _exiting = true;
        _rclone.UnmountAll();
        _trayIcon?.Dispose();
    }

    // ------------------------------------------------------------- profiles

    private void RefreshProfileList()
    {
        ProfileList.ItemsSource = null;
        ProfileList.ItemsSource = _settings.Profiles;
        ProfileList.SelectedItem = Selected;
        RemoveProfileButton.IsEnabled = _settings.Profiles.Count > 1;
    }

    private void ProfileList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || ProfileList.SelectedItem is not DriveProfile profile) return;
        SaveProfileFromUi(Selected);
        _settings.SelectedProfileId = profile.Id;
        SettingsStore.Save(_settings);
        LoadProfileIntoUi(profile);
        RefreshStatus();
        _ = RefreshAccountInfoAsync();
    }

    private void AddProfile_Click(object sender, RoutedEventArgs e)
    {
        SaveAll();
        var usedLetters = _settings.Profiles.Select(p => p.DriveLetter).ToHashSet();
        var letter = Enumerable.Range('D', 23)
            .Select(c => $"{(char)c}:")
            .FirstOrDefault(l => !usedLetters.Contains(l)) ?? "X:";
        var profile = new DriveProfile
        {
            Name = $"Drive {_settings.Profiles.Count + 1}",
            DriveLetter = letter,
        };
        profile.CachePath = SettingsStore.DefaultCachePath(profile.Id);
        _settings.Profiles.Add(profile);
        _settings.SelectedProfileId = profile.Id;
        SettingsStore.Save(_settings);
        RefreshProfileList();
        LoadProfileIntoUi(profile);
        RefreshStatus();
    }

    private void RemoveProfile_Click(object sender, RoutedEventArgs e)
    {
        if (_settings.Profiles.Count <= 1) return;
        var profile = Selected;
        var result = MessageBox.Show(
            $"Remove '{profile.Name}' ({profile.DriveLetter})? " +
            "Files in the cloud are not deleted.",
            "Cloud Drive Launcher", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (result != MessageBoxResult.Yes) return;

        _rclone.Unmount(profile.Id);
        _settings.Profiles.Remove(profile);
        _settings.SelectedProfileId = _settings.Profiles[0].Id;
        SettingsStore.Save(_settings);
        RefreshProfileList();
        LoadProfileIntoUi(Selected);
        RefreshStatus();
    }

    private void ProviderBox_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        UpdateCredentialPanels();
    }

    private void UpdateCredentialPanels()
    {
        var provider = (CloudProvider)Math.Max(0, ProviderBox.SelectedIndex);
        GoogleCredsPanel.Visibility =
            provider == CloudProvider.GoogleDrive ? Visibility.Visible : Visibility.Collapsed;
        MegaCredsPanel.Visibility =
            provider == CloudProvider.Mega ? Visibility.Visible : Visibility.Collapsed;
        TelegramCredsPanel.Visibility =
            provider == CloudProvider.Telegram ? Visibility.Visible : Visibility.Collapsed;
    }

    private void LoadProfileIntoUi(DriveProfile profile)
    {
        var wasLoading = _loading;
        _loading = true;
        NameBox.Text = profile.Name;
        ProviderBox.SelectedIndex = (int)profile.Provider;
        DriveLetterBox.SelectedItem = profile.DriveLetter;
        if (DriveLetterBox.SelectedIndex < 0) DriveLetterBox.SelectedItem = "X:";
        RemoteFolderBox.Text = profile.RemoteFolder;
        CacheSizeBox.SelectedItem = CacheSizeBox.Items.OfType<ComboBoxItem>()
            .FirstOrDefault(i => (string)i.Content == profile.CacheSize)
            ?? CacheSizeBox.Items[2];
        BandwidthBox.SelectedItem = BandwidthBox.Items.OfType<ComboBoxItem>()
            .FirstOrDefault(i => (string)i.Tag == profile.BandwidthLimit)
            ?? BandwidthBox.Items[0];
        CachePathBox.Text = profile.CachePath;
        ClientIdBox.Text = profile.ClientId;
        ClientSecretBox.Password = profile.GetClientSecret();
        MegaEmailBox.Text = profile.MegaEmail;
        MegaPasswordBox.Password = profile.GetMegaPassword();
        TelegramApiIdBox.Text = profile.TelegramApiId;
        TelegramApiHashBox.Password = profile.GetTelegramApiHash();
        TelegramPhoneBox.Text = profile.TelegramPhone;
        TelegramEncryptionBox.Password = profile.GetTelegramEncryptionPassword();
        AutoMountCheck.IsChecked = profile.AutoMount;
        ReadOnlyCheck.IsChecked = profile.ReadOnly;
        DriveLetterText.Text = profile.DriveLetter;
        UpdateCredentialPanels();
        _loading = wasLoading;
        _ = RefreshCacheSizeAsync(profile);
    }

    private void SaveProfileFromUi(DriveProfile profile)
    {
        if (_loading) return;
        profile.Name = string.IsNullOrWhiteSpace(NameBox.Text)
            ? CloudProviderInfo.DisplayName(profile.Provider)
            : NameBox.Text.Trim();
        profile.Provider = (CloudProvider)Math.Max(0, ProviderBox.SelectedIndex);
        profile.DriveLetter = (string)(DriveLetterBox.SelectedItem ?? "X:");
        profile.RemoteFolder = RemoteFolderBox.Text.Trim();
        profile.CacheSize = (string)((ComboBoxItem?)CacheSizeBox.SelectedItem)?.Content! ?? "20G";
        profile.BandwidthLimit = (string)((ComboBoxItem?)BandwidthBox.SelectedItem)?.Tag! ?? "off";
        profile.CachePath = string.IsNullOrWhiteSpace(CachePathBox.Text)
            ? SettingsStore.DefaultCachePath(profile.Id)
            : CachePathBox.Text.Trim();
        profile.ClientId = ClientIdBox.Text.Trim();
        profile.SetClientSecret(ClientSecretBox.Password);
        profile.MegaEmail = MegaEmailBox.Text.Trim();
        profile.SetMegaPassword(MegaPasswordBox.Password);
        profile.TelegramApiId = TelegramApiIdBox.Text.Trim();
        profile.SetTelegramApiHash(TelegramApiHashBox.Password);
        profile.TelegramPhone = TelegramPhoneBox.Text.Trim();
        profile.SetTelegramEncryptionPassword(TelegramEncryptionBox.Password);
        profile.AutoMount = AutoMountCheck.IsChecked == true;
        profile.ReadOnly = ReadOnlyCheck.IsChecked == true;
    }

    private void SaveAll()
    {
        SaveProfileFromUi(Selected);
        _settings.RunAtStartup = StartupCheck.IsChecked == true;
        _settings.MinimizeToTray = TrayCheck.IsChecked == true;
        _settings.DarkMode = DarkModeCheck.IsChecked == true;
        SaveBackupFromUi();
        SettingsStore.Save(_settings);
        ApplyStartupSetting(_settings.RunAtStartup);
        DriveLetterText.Text = Selected.DriveLetter;
        RefreshProfileList();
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

    // ------------------------------------------------------------- status

    private void RefreshStatus()
    {
        var profile = Selected;
        var winFsp = RcloneService.IsWinFspInstalled();
        WinFspText.Text = winFsp
            ? "WinFsp driver: installed."
            : "WinFsp driver is not installed. Mounting needs it — it is a small, signed driver from winfsp.dev.";
        WinFspButton.Visibility = winFsp ? Visibility.Collapsed : Visibility.Visible;

        var connected = HasAccount(profile);
        if (!connected)
        {
            AccountText.Text = $"No {CloudProviderInfo.DisplayName(profile.Provider)} account connected for this drive yet.";
            StorageBar.Visibility = Visibility.Collapsed;
            StorageText.Text = "";
        }
        ConnectButton.Content = connected
            ? "Reconnect / change account"
            : $"Connect {CloudProviderInfo.DisplayName(profile.Provider)} account";

        DriveLetterText.Text = profile.DriveLetter;

        if (_rclone.IsMounted(profile.Id))
        {
            StatusDot.Fill = (Brush)FindResource("Accent");
            StatusText.Text = $"{profile.Name} mounted as {profile.DriveLetter}";
            StatusDetail.Text = profile.ReadOnly
                ? "Read-only: files can be opened and copied out, nothing can be changed."
                : "Ready in This PC. Files you delete go to the cloud trash.";
            MountButton.Content = "Unmount drive";
            OpenDriveButton.IsEnabled = true;
        }
        else if (_rclonePath == null)
        {
            StatusDot.Fill = (Brush)FindResource("Danger");
            StatusText.Text = "rclone is missing";
            StatusDetail.Text = "Add rclone.exe in a 'tools' folder beside the app.";
            MountButton.Content = "Mount drive";
            OpenDriveButton.IsEnabled = false;
        }
        else if (!connected)
        {
            StatusDot.Fill = (Brush)FindResource("Warn");
            StatusText.Text = "Not connected";
            StatusDetail.Text = "Connect the account, then mount the drive.";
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
            StatusDetail.Text = $"{profile.Name} will appear as {profile.DriveLetter} in This PC.";
            MountButton.Content = "Mount drive";
            OpenDriveButton.IsEnabled = false;
        }
    }

    private async Task RefreshAccountInfoAsync()
    {
        var profile = Selected;
        if (profile.Provider == CloudProvider.Telegram)
        {
            var tg = GetTelegram(profile);
            if (tg.IsConnected)
            {
                AccountText.Text = $"Connected: {tg.AccountName} (Telegram)";
                StorageBar.Visibility = Visibility.Collapsed;
                StorageText.Text =
                    $"{tg.FileCount} files, {FormatBytes(tg.TotalBytes)} stored in your private channel.";
            }
            return;
        }
        if (_rclonePath == null || !HasAccount(profile)) return;

        var storage = await _rclone.GetStorageAsync(_rclonePath, profile);
        if (Selected.Id != profile.Id) return;
        if (storage is { Total: > 0 })
        {
            StorageBar.Visibility = Visibility.Visible;
            StorageBar.Value = Math.Clamp(storage.Used * 100.0 / storage.Total, 0, 100);
            StorageText.Text =
                $"{FormatBytes(storage.Used)} used of {FormatBytes(storage.Total)}" +
                $"  ·  {FormatBytes(storage.Free)} free" +
                (storage.Trashed > 0 ? $"  ·  {FormatBytes(storage.Trashed)} in trash" : "");
        }

        var account = await _rclone.GetGoogleAccountAsync(_rclonePath, profile);
        if (Selected.Id != profile.Id) return;
        AccountText.Text = account != null
            ? $"Connected: {account}"
            : $"{CloudProviderInfo.DisplayName(profile.Provider)} account connected on this PC.";
    }

    private async Task RefreshCacheSizeAsync(DriveProfile profile)
    {
        CacheText.Text = "Cache: measuring...";
        var bytes = await Task.Run(() =>
        {
            try
            {
                if (!Directory.Exists(profile.CachePath)) return 0L;
                return new DirectoryInfo(profile.CachePath)
                    .EnumerateFiles("*", SearchOption.AllDirectories)
                    .Sum(f => f.Length);
            }
            catch { return -1L; }
        });
        if (Selected.Id == profile.Id)
            CacheText.Text = bytes < 0
                ? "Cache size could not be measured."
                : $"Cache currently uses {FormatBytes(bytes)} on this PC (limit {profile.CacheSize}).";
    }

    private static string FormatBytes(long bytes)
    {
        string[] units = { "B", "KB", "MB", "GB", "TB" };
        double value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }
        return $"{value:0.#} {units[unit]}";
    }

    // ------------------------------------------------------------- actions

    private async void ConnectButton_Click(object sender, RoutedEventArgs e)
    {
        if (_rclonePath == null)
        {
            MessageBox.Show("rclone.exe was not found, so sign-in cannot start.",
                "Cloud Drive Launcher", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        SaveAll();
        var profile = Selected;
        if (profile.Provider == CloudProvider.Telegram)
        {
            await ConnectTelegramAsync(profile);
            return;
        }
        if (profile.Provider == CloudProvider.Mega &&
            (string.IsNullOrWhiteSpace(profile.MegaEmail) ||
             string.IsNullOrWhiteSpace(profile.GetMegaPassword())))
        {
            MessageBox.Show("Enter your MEGA email and password first.",
                "Cloud Drive Launcher", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        ConnectButton.IsEnabled = false;
        StatusText.Text = CloudProviderInfo.UsesOAuth(profile.Provider)
            ? "Waiting for sign-in"
            : "Connecting";
        StatusDetail.Text = CloudProviderInfo.UsesOAuth(profile.Provider)
            ? "Finish signing in in your browser, then come back here."
            : "Checking your MEGA sign-in...";
        Log(profile, "Connecting account...");

        var ok = await _rclone.ConnectAccountAsync(_rclonePath, profile);
        ConnectButton.IsEnabled = true;
        Log(profile, ok ? "Account connected." : "Sign-in did not complete.");
        RefreshStatus();
        if (ok) await RefreshAccountInfoAsync();
    }

    private void MountButton_Click(object sender, RoutedEventArgs e)
    {
        SaveAll();
        var profile = Selected;
        if (_rclone.IsMounted(profile.Id))
        {
            if (!ConfirmStopTransfers("unmount this drive")) return;
            _rclone.Unmount(profile.Id);
            if (_telegram.TryGetValue(profile.Id, out var tg)) tg.StopServer();
            SyncText.Text = "";
            Log(profile, "Unmounting. Only this drive was stopped.");
            RefreshStatus();
            return;
        }
        Mount(profile);
    }

    private void Mount(DriveProfile profile)
    {
        if (profile.Provider == CloudProvider.Telegram)
        {
            _ = MountTelegramAsync(profile);
            return;
        }
        if (_rclonePath == null || !HasAccount(profile) ||
            !RcloneService.IsWinFspInstalled())
        {
            RefreshStatus();
            return;
        }

        var clash = _settings.Profiles.FirstOrDefault(p =>
            p.Id != profile.Id && p.DriveLetter == profile.DriveLetter &&
            _rclone.IsMounted(p.Id));
        if (clash != null)
        {
            MessageBox.Show(
                $"{profile.DriveLetter} is already used by '{clash.Name}'. " +
                "Give this drive a different letter.",
                "Cloud Drive Launcher", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (Directory.Exists(profile.DriveLetter + "\\") && !_rclone.IsMounted(profile.Id))
        {
            MessageBox.Show($"{profile.DriveLetter} is already in use on this PC. Pick another letter.",
                "Cloud Drive Launcher", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        Log(profile, $"Mounting as {profile.DriveLetter}" +
                     (profile.ReadOnly ? " (read-only)" : "") +
                     $" — cache {profile.CacheSize} at {profile.CachePath}");
        if (_rclone.Mount(_rclonePath, profile))
        {
            var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                RefreshStatus();
                if (_rclone.IsMounted(profile.Id))
                    Notify("Drive mounted", $"{profile.Name} is ready as {profile.DriveLetter}.");
            };
            timer.Start();
        }
        RefreshStatus();
    }

    private void OnMountExited(string profileId, bool wanted)
    {
        var profile = _settings.Profiles.FirstOrDefault(p => p.Id == profileId);
        if (profile == null) return;
        Log(profile, "Mount ended.");
        RefreshStatus();

        // Auto-reconnect: the mount dropped on its own (network, sleep...).
        if (wanted && !_exiting)
        {
            Log(profile, "Reconnecting in 10 seconds...");
            var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                if (!_exiting && !_rclone.IsMounted(profile.Id))
                {
                    Log(profile, "Reconnecting...");
                    Mount(profile);
                }
            };
            timer.Start();
        }
    }

    private void OpenDriveButton_Click(object sender, RoutedEventArgs e) =>
        Process.Start(new ProcessStartInfo
        {
            FileName = Selected.DriveLetter + "\\",
            UseShellExecute = true
        });

    private void BrowseCache_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "Choose the cache folder" };
        if (dialog.ShowDialog() == true)
            CachePathBox.Text = dialog.FolderName;
    }

    private async void ClearCache_Click(object sender, RoutedEventArgs e)
    {
        SaveAll();
        var profile = Selected;
        if (_rclone.IsMounted(profile.Id))
        {
            MessageBox.Show("Unmount this drive first, then clear its cache.",
                "Cloud Drive Launcher", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var result = MessageBox.Show(
            "Delete the cached copies on this PC? Files in the cloud are not touched; " +
            "they will download again when opened.",
            "Cloud Drive Launcher", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (result != MessageBoxResult.Yes) return;

        await Task.Run(() =>
        {
            try
            {
                if (Directory.Exists(profile.CachePath))
                    Directory.Delete(profile.CachePath, recursive: true);
            }
            catch { /* reported by the size re-measure below */ }
        });
        Log(profile, "Cache cleared.");
        await RefreshCacheSizeAsync(profile);
    }

    private void WinFspButton_Click(object sender, RoutedEventArgs e) =>
        Process.Start(new ProcessStartInfo
        {
            FileName = "https://winfsp.dev/rel/",
            UseShellExecute = true
        });

    // ------------------------------------------------------------- backup

    private void LoadBackupIntoUi()
    {
        var backup = _settings.Backup;
        BackupEnabledCheck.IsChecked = backup.Enabled;
        BackupLocalBox.Text = backup.LocalFolder;
        BackupRemoteBox.Text = backup.RemoteFolder;
        BackupIntervalBox.SelectedItem = BackupIntervalBox.Items.OfType<ComboBoxItem>()
            .FirstOrDefault(i => (string)i.Tag == backup.IntervalMinutes.ToString())
            ?? BackupIntervalBox.Items[1];
    }

    private void SaveBackupFromUi()
    {
        if (_loading) return;
        var backup = _settings.Backup;
        backup.Enabled = BackupEnabledCheck.IsChecked == true;
        backup.LocalFolder = BackupLocalBox.Text.Trim();
        backup.RemoteFolder = string.IsNullOrWhiteSpace(BackupRemoteBox.Text)
            ? "CloudDriveLauncher Backup"
            : BackupRemoteBox.Text.Trim();
        backup.ProfileId = Selected.Id;
        backup.IntervalMinutes =
            int.TryParse((string?)((ComboBoxItem?)BackupIntervalBox.SelectedItem)?.Tag,
                out var minutes) ? minutes : 30;
    }

    private void RestartBackupTimer()
    {
        _backupTimer.Stop();
        _backupTimer.Interval =
            TimeSpan.FromMinutes(Math.Max(5, _settings.Backup.IntervalMinutes));
        if (_settings.Backup.Enabled) _backupTimer.Start();
    }

    private void BrowseBackup_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "Choose the folder to back up" };
        if (dialog.ShowDialog() == true)
            BackupLocalBox.Text = dialog.FolderName;
    }

    private async void SyncNow_Click(object sender, RoutedEventArgs e)
    {
        SaveAll();
        RestartBackupTimer();
        await RunBackupAsync(manual: true);
    }

    private async Task RunBackupAsync(bool manual)
    {
        if (_backupRunning || _rclonePath == null) return;
        var backup = _settings.Backup;
        if (!manual && !backup.Enabled) return;

        var profile = _settings.Profiles.FirstOrDefault(p => p.Id == backup.ProfileId)
                      ?? Selected;
        if (string.IsNullOrWhiteSpace(backup.LocalFolder) ||
            !Directory.Exists(backup.LocalFolder))
        {
            if (manual)
                MessageBox.Show("Choose a folder on this PC to back up first.",
                    "Cloud Drive Launcher", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (profile.Provider == CloudProvider.Telegram)
        {
            if (manual)
                MessageBox.Show("Backup mirroring works with the rclone clouds. For Telegram, copy files to the drive directly.",
                    "Cloud Drive Launcher", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (!HasAccount(profile))
        {
            if (manual)
                MessageBox.Show($"Connect the {profile.Name} account first.",
                    "Cloud Drive Launcher", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        _backupRunning = true;
        SyncNowButton.IsEnabled = false;
        BackupStatusText.Text = "Backing up...";
        Log(profile, $"Backup: mirroring {backup.LocalFolder} to {backup.RemoteFolder}");
        try
        {
            var ok = await _rclone.SyncBackupAsync(
                _rclonePath, profile, backup.LocalFolder, backup.RemoteFolder);
            BackupStatusText.Text = ok
                ? $"Last backup {DateTime.Now:HH:mm} — done."
                : "Backup failed — see activity log.";
            Log(profile, ok ? "Backup finished." : "Backup failed.");
            if (ok) Notify("Backup finished", $"{backup.LocalFolder} is mirrored to {profile.Name}.");
        }
        finally
        {
            _backupRunning = false;
            SyncNowButton.IsEnabled = true;
        }
    }


    // ------------------------------------------------------------- telegram

    private string? PromptDialog(string title, string label, bool password = false)
    {
        var box = password
            ? (Control)new PasswordBox { Margin = new Thickness(0, 8, 0, 0) }
            : new TextBox { Margin = new Thickness(0, 8, 0, 0) };
        var ok = new Button
        {
            Content = "Continue",
            Style = (Style)FindResource("PrimaryButton"),
            Margin = new Thickness(0, 16, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Right,
            MinWidth = 120,
        };
        var cancel = new Button
        {
            Content = "Cancel",
            Style = (Style)FindResource("GhostButton"),
            Margin = new Thickness(0, 16, 10, 0),
            HorizontalAlignment = HorizontalAlignment.Right,
            MinWidth = 100,
        };
        var buttons = new Grid();
        buttons.Children.Add(cancel);
        buttons.Children.Add(ok);
        var panel = new StackPanel { Margin = new Thickness(22) };
        panel.Children.Add(new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(box);
        panel.Children.Add(buttons);
        var dialog = new Window
        {
            Title = title,
            Width = 420,
            SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = this,
            Background = (Brush)FindResource("Surface"),
            Content = panel,
        };
        ok.Click += (_, _) => dialog.DialogResult = true;
        cancel.Click += (_, _) => dialog.DialogResult = false;
        box.Focus();
        if (dialog.ShowDialog() != true) return null;
        return box is PasswordBox pw ? pw.Password : ((TextBox)box).Text;
    }

    private async Task<bool> ConnectTelegramAsync(DriveProfile profile)
    {
        SaveAll();
        if (string.IsNullOrWhiteSpace(profile.TelegramApiId) ||
            string.IsNullOrWhiteSpace(profile.GetTelegramApiHash()))
        {
            MessageBox.Show(
                "Enter your Telegram api_id and api_hash first. Get them free from my.telegram.org > API development tools.",
                "Cloud Drive Launcher", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }

        ConnectButton.IsEnabled = false;
        StatusText.Text = "Signing in to Telegram";
        StatusDetail.Text = "Follow the prompts. The code arrives in your Telegram app.";
        try
        {
            var ok = await GetTelegram(profile).ConnectAsync(kind =>
                Task.FromResult(kind switch
                {
                    "phone" => PromptDialog("Telegram sign-in",
                        "Your phone number with country code, e.g. +91..."),
                    "verification_code" => PromptDialog("Telegram sign-in",
                        "Enter the code Telegram sent you."),
                    "password" => PromptDialog("Telegram sign-in",
                        "Enter your two-step verification password.", password: true),
                    "name" => PromptDialog("Telegram sign-in",
                        "This number has no Telegram account yet. Enter your name to create one."),
                    _ => PromptDialog("Telegram sign-in", $"Enter your {kind}."),
                }));
            SettingsStore.Save(_settings);
            Log(profile, ok ? "Telegram account connected." : "Telegram sign-in cancelled.");
            RefreshStatus();
            if (ok) await RefreshAccountInfoAsync();
            return ok;
        }
        catch (Exception ex)
        {
            Log(profile, "Telegram sign-in failed: " + ex.Message);
            MessageBox.Show("Telegram sign-in failed: " + ex.Message,
                "Cloud Drive Launcher", MessageBoxButton.OK, MessageBoxImage.Warning);
            RefreshStatus();
            return false;
        }
        finally
        {
            ConnectButton.IsEnabled = true;
        }
    }

    private async Task MountTelegramAsync(DriveProfile profile)
    {
        if (_rclonePath == null || !RcloneService.IsWinFspInstalled())
        {
            RefreshStatus();
            return;
        }
        var tg = GetTelegram(profile);
        if (!tg.IsConnected && !await ConnectTelegramAsync(profile))
            return;

        var clash = _settings.Profiles.FirstOrDefault(p =>
            p.Id != profile.Id && p.DriveLetter == profile.DriveLetter &&
            _rclone.IsMounted(p.Id));
        if (clash != null)
        {
            MessageBox.Show(
                $"{profile.DriveLetter} is already used by '{clash.Name}'. Give this drive a different letter.",
                "Cloud Drive Launcher", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        try
        {
            tg.StartServer();
            Log(profile, $"Mounting Telegram as {profile.DriveLetter}.");
            if (_rclone.MountWebDav(_rclonePath, profile, tg.Port, tg.Token))
            {
                var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
                timer.Tick += (_, _) =>
                {
                    timer.Stop();
                    RefreshStatus();
                    if (_rclone.IsMounted(profile.Id))
                        Notify("Drive mounted", $"{profile.Name} is ready as {profile.DriveLetter}.");
                };
                timer.Start();
            }
        }
        catch (Exception ex)
        {
            Log(profile, "Telegram mount failed: " + ex.Message);
            MessageBox.Show("Telegram mount failed: " + ex.Message,
                "Cloud Drive Launcher", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        RefreshStatus();
    }

    // ------------------------------------------------------------- update check

    private async Task CheckForUpdateAsync()
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("CloudDriveLauncher");
            var json = await http.GetStringAsync(
                "https://api.github.com/repos/aazimameen1122/CloudDriveLauncher/releases/latest");
            using var doc = JsonDocument.Parse(json);
            var tag = doc.RootElement.GetProperty("tag_name").GetString() ?? "";
            _updateUrl = doc.RootElement.GetProperty("html_url").GetString();

            if (Version.TryParse(tag.TrimStart('v'), out var latest) &&
                Version.TryParse(CurrentVersion, out var current) &&
                latest > current)
            {
                UpdateText.Text =
                    $"A new version is available: {tag} (you have v{CurrentVersion}).";
                UpdateBanner.Visibility = Visibility.Visible;
            }
        }
        catch
        {
            // Offline or rate-limited: update check is best-effort.
        }
    }

    private void UpdateButton_Click(object sender, RoutedEventArgs e)
    {
        if (_updateUrl != null)
            Process.Start(new ProcessStartInfo
            {
                FileName = _updateUrl,
                UseShellExecute = true
            });
    }

    // ------------------------------------------------------------- log

    private void OnRcloneOutput(string profileId, string line)
    {
        var profile = _settings.Profiles.FirstOrDefault(p => p.Id == profileId);
        Log(profile, line);
        if (profile != null && profile.Id == Selected.Id &&
            line.Contains("Transferred:", StringComparison.OrdinalIgnoreCase))
            SyncText.Text = line.Trim();
        if (profile != null && !_rclone.IsMounted(profile.Id))
            RefreshStatus();
    }

    private void Log(DriveProfile? profile, string message)
    {
        var prefix = profile == null ? "" : $"[{profile.Name}] ";
        LogBox.AppendText($"[{DateTime.Now:HH:mm:ss}] {prefix}{message}{Environment.NewLine}");
        LogBox.ScrollToEnd();
    }

    private void Log(string message) => Log(null, message);
}
