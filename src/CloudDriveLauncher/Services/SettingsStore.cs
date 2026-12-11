using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace CloudDriveLauncher.Services;

public sealed class AppSettings
{
    public string DriveLetter { get; set; } = "X:";
    public string CachePath { get; set; } = "";
    public string CacheSize { get; set; } = "20G";
    public bool AutoMount { get; set; }
    public bool RunAtStartup { get; set; }
    public string ClientId { get; set; } = "";

    // The Google client secret is never stored in plain text. It is kept
    // DPAPI-encrypted for the current Windows user, so copying this file
    // to another PC or another account does not reveal it.
    public string ClientSecretProtected { get; set; } = "";

    public string GetClientSecret()
    {
        if (string.IsNullOrWhiteSpace(ClientSecretProtected)) return "";
        try
        {
            var bytes = ProtectedData.Unprotect(
                Convert.FromBase64String(ClientSecretProtected), null,
                DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(bytes);
        }
        catch
        {
            return "";
        }
    }

    public void SetClientSecret(string secret)
    {
        ClientSecretProtected = string.IsNullOrWhiteSpace(secret)
            ? ""
            : Convert.ToBase64String(ProtectedData.Protect(
                Encoding.UTF8.GetBytes(secret), null,
                DataProtectionScope.CurrentUser));
    }
}

public static class SettingsStore
{
    public static string AppDataDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "CloudDriveLauncher");

    private static string SettingsPath => Path.Combine(AppDataDir, "settings.json");

    public static string DefaultCachePath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "CloudDriveLauncher", "Cache");

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(SettingsPath))
            {
                var loaded = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(SettingsPath));
                if (loaded != null)
                {
                    if (string.IsNullOrWhiteSpace(loaded.CachePath))
                        loaded.CachePath = DefaultCachePath;
                    return loaded;
                }
            }
        }
        catch
        {
            // A corrupt settings file should never stop the app opening.
        }

        return new AppSettings { CachePath = DefaultCachePath };
    }

    public static void Save(AppSettings settings)
    {
        Directory.CreateDirectory(AppDataDir);
        File.WriteAllText(SettingsPath,
            JsonSerializer.Serialize(settings, new JsonSerializerOptions { WriteIndented = true }));
    }
}
