using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace CloudDriveLauncher.Services;

public enum CloudProvider
{
    GoogleDrive,
    OneDrive,
    Dropbox,
    Mega,
    Telegram,
}

public static class CloudProviderInfo
{
    public static string DisplayName(CloudProvider provider) => provider switch
    {
        CloudProvider.GoogleDrive => "Google Drive",
        CloudProvider.OneDrive => "OneDrive",
        CloudProvider.Dropbox => "Dropbox",
        CloudProvider.Mega => "MEGA",
        CloudProvider.Telegram => "Telegram",
        _ => provider.ToString(),
    };

    /// <summary>rclone backend name for config create.</summary>
    public static string Backend(CloudProvider provider) => provider switch
    {
        CloudProvider.GoogleDrive => "drive",
        CloudProvider.OneDrive => "onedrive",
        CloudProvider.Dropbox => "dropbox",
        CloudProvider.Mega => "mega",
        CloudProvider.Telegram => "telegram",
        _ => "drive",
    };

    public static bool UsesOAuth(CloudProvider provider) =>
        provider is not (CloudProvider.Mega or CloudProvider.Telegram);
}

/// <summary>One cloud account mounted as one drive letter.</summary>
public sealed class DriveProfile
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public string Name { get; set; } = "Google Drive";
    public CloudProvider Provider { get; set; } = CloudProvider.GoogleDrive;
    public string DriveLetter { get; set; } = "X:";
    /// <summary>Optional sub-folder inside the cloud to mount instead of the root.</summary>
    public string RemoteFolder { get; set; } = "";
    public string CachePath { get; set; } = "";
    public string CacheSize { get; set; } = "20G";
    public bool AutoMount { get; set; }
    public bool ReadOnly { get; set; }
    /// <summary>"off", or a number of MB/s such as "5".</summary>
    public string BandwidthLimit { get; set; } = "off";

    // Optional custom Google API credentials.
    public string ClientId { get; set; } = "";
    public string ClientSecretProtected { get; set; } = "";

    // MEGA sign-in (email + password), password DPAPI-encrypted.
    public string MegaEmail { get; set; } = "";
    public string MegaPasswordProtected { get; set; } = "";

    // Telegram sign-in: the user's own api_id/api_hash from my.telegram.org.
    public string TelegramApiId { get; set; } = "";
    public string TelegramApiHashProtected { get; set; } = "";
    public string TelegramPhone { get; set; } = "";
    /// <summary>Optional password: files are AES-256 encrypted before upload.</summary>
    public string TelegramEncryptionPasswordProtected { get; set; } = "";

    /// <summary>rclone remote name, unique per profile.</summary>
    public string RemoteName => "cdl_" + Id;

    public string RemotePath =>
        string.IsNullOrWhiteSpace(RemoteFolder)
            ? RemoteName + ":"
            : RemoteName + ":" + RemoteFolder.Trim().Trim('/');

    public string GetClientSecret() => Unprotect(ClientSecretProtected);
    public void SetClientSecret(string secret) => ClientSecretProtected = Protect(secret);
    public string GetMegaPassword() => Unprotect(MegaPasswordProtected);
    public void SetMegaPassword(string password) => MegaPasswordProtected = Protect(password);
    public string GetTelegramApiHash() => Unprotect(TelegramApiHashProtected);
    public void SetTelegramApiHash(string hash) => TelegramApiHashProtected = Protect(hash);
    public string GetTelegramEncryptionPassword() => Unprotect(TelegramEncryptionPasswordProtected);
    public void SetTelegramEncryptionPassword(string password) =>
        TelegramEncryptionPasswordProtected = Protect(password);

    // Secrets are never stored in plain text. They are DPAPI-encrypted for
    // the current Windows user, so copying the settings file to another PC
    // or account does not reveal them.
    private static string Protect(string value) =>
        string.IsNullOrWhiteSpace(value)
            ? ""
            : Convert.ToBase64String(ProtectedData.Protect(
                Encoding.UTF8.GetBytes(value), null, DataProtectionScope.CurrentUser));

    private static string Unprotect(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        try
        {
            return Encoding.UTF8.GetString(ProtectedData.Unprotect(
                Convert.FromBase64String(value), null, DataProtectionScope.CurrentUser));
        }
        catch
        {
            return "";
        }
    }

    public override string ToString() => $"{Name}  ({DriveLetter})";
}

public sealed class BackupSettings
{
    public bool Enabled { get; set; }
    public string LocalFolder { get; set; } = "";
    public string ProfileId { get; set; } = "";
    public string RemoteFolder { get; set; } = "CloudDriveLauncher Backup";
    public int IntervalMinutes { get; set; } = 30;
}

public sealed class AppSettings
{
    public List<DriveProfile> Profiles { get; set; } = new();
    public string SelectedProfileId { get; set; } = "";
    public bool RunAtStartup { get; set; }
    public bool DarkMode { get; set; }
    public bool MinimizeToTray { get; set; } = true;
    public BackupSettings Backup { get; set; } = new();

    // ---- v2 single-drive fields, kept only so old settings migrate ----
    public string? DriveLetter { get; set; }
    public string? CachePath { get; set; }
    public string? CacheSize { get; set; }
    public bool? AutoMount { get; set; }
    public string? ClientId { get; set; }
    public string? ClientSecretProtected { get; set; }
}

public static class SettingsStore
{
    public static string AppDataDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "CloudDriveLauncher");

    private static string SettingsPath => Path.Combine(AppDataDir, "settings.json");

    public static string DefaultCachePath(string profileId) =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "CloudDriveLauncher", "Cache", profileId);

    public static AppSettings Load()
    {
        AppSettings? loaded = null;
        try
        {
            if (File.Exists(SettingsPath))
                loaded = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(SettingsPath));
        }
        catch
        {
            // A corrupt settings file should never stop the app opening.
        }

        loaded ??= new AppSettings();

        if (loaded.Profiles.Count == 0)
        {
            // First run, or migrating from the v2 single-drive settings.
            var profile = new DriveProfile
            {
                Name = "Google Drive",
                DriveLetter = loaded.DriveLetter ?? "X:",
                CacheSize = loaded.CacheSize ?? "20G",
                AutoMount = loaded.AutoMount ?? false,
                ClientId = loaded.ClientId ?? "",
                ClientSecretProtected = loaded.ClientSecretProtected ?? "",
            };
            profile.CachePath = string.IsNullOrWhiteSpace(loaded.CachePath)
                ? DefaultCachePath(profile.Id)
                : loaded.CachePath;
            loaded.Profiles.Add(profile);
            loaded.SelectedProfileId = profile.Id;
        }

        foreach (var profile in loaded.Profiles)
            if (string.IsNullOrWhiteSpace(profile.CachePath))
                profile.CachePath = DefaultCachePath(profile.Id);

        if (loaded.Profiles.All(p => p.Id != loaded.SelectedProfileId))
            loaded.SelectedProfileId = loaded.Profiles[0].Id;

        // v2 migration fields are not written back.
        loaded.DriveLetter = loaded.CachePath = loaded.CacheSize = null;
        loaded.ClientId = loaded.ClientSecretProtected = null;
        loaded.AutoMount = null;
        return loaded;
    }

    public static void Save(AppSettings settings)
    {
        Directory.CreateDirectory(AppDataDir);
        File.WriteAllText(SettingsPath,
            JsonSerializer.Serialize(settings, new JsonSerializerOptions { WriteIndented = true }));
    }
}
