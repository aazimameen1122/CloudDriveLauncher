using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Win32;

namespace CloudDriveLauncher.Services;

public sealed record StorageInfo(long Total, long Used, long Free, long Trashed);

/// <summary>
/// Safe wrapper around rclone, one mount process per drive profile.
///
/// Safety rules (learned from the old circulated build):
///  - It only ever stops rclone processes it started itself.
///    No `taskkill /IM rclone.exe`, no killing Explorer,
///    no `net use * /delete` wiping every network drive.
///  - Secrets travel through environment variables, never on the
///    command line where other programs can read the process list.
///  - Deleted files go to the cloud trash (no --drive-use-trash=false).
/// </summary>
public sealed class RcloneService
{
    private readonly Dictionary<string, Process> _mounts = new();
    private readonly HashSet<string> _wantedMounted = new();
    private readonly Dictionary<string, DateTime> _lastTransfer = new();
    private readonly Dictionary<string, bool> _transferring = new();

    /// <summary>(profileId, line)</summary>
    public event Action<string, string>? Output;
    /// <summary>(profileId, wasWanted) — a mount process ended.</summary>
    public event Action<string, bool>? MountExited;
    /// <summary>(profileId) — an upload/download just finished.</summary>
    public event Action<string>? TransferFinished;

    public bool IsMounted(string profileId) =>
        _mounts.TryGetValue(profileId, out var p) && !p.HasExited;

    public bool AnyMounted => _mounts.Values.Any(p => !p.HasExited);

    /// <summary>True while bytes are moving, or moved in the last 20 seconds.</summary>
    public bool IsTransferring(string profileId) =>
        (_transferring.TryGetValue(profileId, out var active) && active) ||
        (_lastTransfer.TryGetValue(profileId, out var at) &&
         DateTime.Now - at < TimeSpan.FromSeconds(20));

    public bool AnyTransferring => _mounts.Keys.Any(IsTransferring);

    public static string? FindRclone()
    {
        var bundled = Path.Combine(AppContext.BaseDirectory, "tools", "rclone.exe");
        if (File.Exists(bundled)) return bundled;

        var beside = Path.Combine(AppContext.BaseDirectory, "rclone.exe");
        if (File.Exists(beside)) return beside;

        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "")
                     .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(dir.Trim(), "rclone.exe");
            if (File.Exists(candidate)) return candidate;
        }

        return null;
    }

    public static bool IsWinFspInstalled()
    {
        foreach (var keyPath in new[] { @"SOFTWARE\WinFsp", @"SOFTWARE\WOW6432Node\WinFsp" })
        {
            using var key = Registry.LocalMachine.OpenSubKey(keyPath);
            if (key?.GetValue("InstallDir") is string dir &&
                (File.Exists(Path.Combine(dir, "bin", "winfsp-x64.dll")) ||
                 File.Exists(Path.Combine(dir, "bin", "winfsp-x86.dll"))))
                return true;
        }
        return false;
    }

    public static string RcloneConfigPath =>
        Path.Combine(SettingsStore.AppDataDir, "rclone.conf");

    public bool HasAccount(DriveProfile profile)
    {
        try
        {
            if (!File.Exists(RcloneConfigPath)) return false;
            var config = File.ReadAllText(RcloneConfigPath);
            // v2 used a remote literally named "gdrive"; honour it for the
            // migrated first profile so nobody has to sign in again.
            return config.Contains($"[{profile.RemoteName}]") ||
                   (profile.Provider == CloudProvider.GoogleDrive && config.Contains("[gdrive]"));
        }
        catch
        {
            return false;
        }
    }

    /// <summary>The remote name that actually exists in rclone.conf for this profile.</summary>
    private string EffectiveRemote(DriveProfile profile)
    {
        try
        {
            if (File.Exists(RcloneConfigPath))
            {
                var config = File.ReadAllText(RcloneConfigPath);
                if (!config.Contains($"[{profile.RemoteName}]") &&
                    profile.Provider == CloudProvider.GoogleDrive &&
                    config.Contains("[gdrive]"))
                    return "gdrive";
            }
        }
        catch { /* fall through */ }
        return profile.RemoteName;
    }

    private string EffectiveRemotePath(DriveProfile profile) =>
        string.IsNullOrWhiteSpace(profile.RemoteFolder)
            ? EffectiveRemote(profile) + ":"
            : EffectiveRemote(profile) + ":" + profile.RemoteFolder.Trim().Trim('/');

    private ProcessStartInfo BaseInfo(string rclonePath, DriveProfile profile)
    {
        var info = new ProcessStartInfo
        {
            FileName = rclonePath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        info.ArgumentList.Add("--config");
        info.ArgumentList.Add(RcloneConfigPath);

        if (profile.Provider == CloudProvider.GoogleDrive)
        {
            if (!string.IsNullOrWhiteSpace(profile.ClientId))
                info.Environment["RCLONE_DRIVE_CLIENT_ID"] = profile.ClientId.Trim();
            var secret = profile.GetClientSecret();
            if (!string.IsNullOrWhiteSpace(secret))
                info.Environment["RCLONE_DRIVE_CLIENT_SECRET"] = secret;
        }

        if (profile.Provider == CloudProvider.Mega)
        {
            if (!string.IsNullOrWhiteSpace(profile.MegaEmail))
                info.Environment["RCLONE_MEGA_USER"] = profile.MegaEmail.Trim();
            var password = profile.GetMegaPassword();
            if (!string.IsNullOrWhiteSpace(password))
                info.Environment["RCLONE_MEGA_PASS"] = password;
        }

        return info;
    }

    /// <summary>Creates the remote; OAuth providers open the browser to sign in.</summary>
    public async Task<bool> ConnectAccountAsync(string rclonePath, DriveProfile profile)
    {
        Directory.CreateDirectory(SettingsStore.AppDataDir);
        var info = BaseInfo(rclonePath, profile);
        info.ArgumentList.Add("config");
        info.ArgumentList.Add("create");
        info.ArgumentList.Add(profile.RemoteName);
        info.ArgumentList.Add(CloudProviderInfo.Backend(profile.Provider));
        if (profile.Provider == CloudProvider.GoogleDrive)
        {
            info.ArgumentList.Add("scope");
            info.ArgumentList.Add("drive");
        }

        using var process = Process.Start(info);
        if (process == null) return false;
        PipeOutput(process, profile.Id);
        await process.WaitForExitAsync();
        return process.ExitCode == 0 && HasAccount(profile);
    }

    public bool Mount(string rclonePath, DriveProfile profile)
    {
        if (IsMounted(profile.Id)) return true;
        Directory.CreateDirectory(SettingsStore.AppDataDir);
        Directory.CreateDirectory(profile.CachePath);
        _wantedMounted.Add(profile.Id);

        var info = BaseInfo(rclonePath, profile);
        var args = new List<string>
        {
            "mount", EffectiveRemotePath(profile), profile.DriveLetter,
            "--volname", profile.Name,
            "--vfs-cache-mode", "full",
            "--vfs-cache-max-size", profile.CacheSize,
            "--vfs-cache-max-age", "72h",
            "--vfs-write-back", "30s",
            "--cache-dir", profile.CachePath,
            "--dir-cache-time", "1000h",
            "--poll-interval", "15s",
            "--attr-timeout", "10m",
            "--transfers", "4",
            "--checkers", "8",
            "--stats", "2s",
            "--stats-log-level", "NOTICE",
        };
        if (profile.ReadOnly) args.Add("--read-only");
        if (!string.IsNullOrWhiteSpace(profile.BandwidthLimit) &&
            profile.BandwidthLimit != "off")
        {
            args.Add("--bwlimit");
            args.Add(profile.BandwidthLimit + "M");
        }
        foreach (var arg in args) info.ArgumentList.Add(arg);

        var process = Process.Start(info);
        if (process == null) return false;
        _mounts[profile.Id] = process;
        PipeOutput(process, profile.Id);
        process.EnableRaisingEvents = true;
        process.Exited += (_, _) =>
            MountExited?.Invoke(profile.Id, _wantedMounted.Contains(profile.Id));
        return true;
    }

    /// <summary>
    /// Mounts the app's own local WebDAV server (the Telegram drive).
    /// The bearer token travels in the environment, not the command line.
    /// </summary>
    public bool MountWebDav(string rclonePath, DriveProfile profile, int port, string token)
    {
        if (IsMounted(profile.Id)) return true;
        Directory.CreateDirectory(SettingsStore.AppDataDir);
        Directory.CreateDirectory(profile.CachePath);
        _wantedMounted.Add(profile.Id);

        var info = BaseInfo(rclonePath, profile);
        info.Environment["RCLONE_WEBDAV_BEARER_TOKEN"] = token;
        var args = new List<string>
        {
            "mount", ":webdav:", profile.DriveLetter,
            "--webdav-url", $"http://127.0.0.1:{port}/",
            "--webdav-vendor", "other",
            "--volname", profile.Name,
            "--vfs-cache-mode", "full",
            "--vfs-cache-max-size", profile.CacheSize,
            "--vfs-cache-max-age", "72h",
            "--vfs-write-back", "5s",
            "--cache-dir", profile.CachePath,
            "--dir-cache-time", "10s",
            "--poll-interval", "0",
            "--timeout", "2h",
            "--transfers", "2",
            "--stats", "2s",
            "--stats-log-level", "NOTICE",
            "--no-checksum",
        };
        if (profile.ReadOnly) args.Add("--read-only");
        if (!string.IsNullOrWhiteSpace(profile.BandwidthLimit) &&
            profile.BandwidthLimit != "off")
        {
            args.Add("--bwlimit");
            args.Add(profile.BandwidthLimit + "M");
        }
        foreach (var arg in args) info.ArgumentList.Add(arg);

        var process = Process.Start(info);
        if (process == null) return false;
        _mounts[profile.Id] = process;
        PipeOutput(process, profile.Id);
        process.EnableRaisingEvents = true;
        process.Exited += (_, _) =>
            MountExited?.Invoke(profile.Id, _wantedMounted.Contains(profile.Id));
        return true;
    }

    /// <summary>Stops only this profile's mount. Nothing else is touched.</summary>
    public void Unmount(string profileId)
    {
        _wantedMounted.Remove(profileId);
        if (_mounts.TryGetValue(profileId, out var process) && !process.HasExited)
        {
            try { process.Kill(entireProcessTree: true); }
            catch { /* already gone */ }
        }
        _mounts.Remove(profileId);
        _transferring[profileId] = false;
    }

    public void UnmountAll()
    {
        foreach (var id in _mounts.Keys.ToList()) Unmount(id);
    }

    public async Task<StorageInfo?> GetStorageAsync(string rclonePath, DriveProfile profile)
    {
        try
        {
            var info = BaseInfo(rclonePath, profile);
            info.ArgumentList.Add("about");
            info.ArgumentList.Add(EffectiveRemote(profile) + ":");
            info.ArgumentList.Add("--json");
            using var process = Process.Start(info);
            if (process == null) return null;
            var stdout = await process.StandardOutput.ReadToEndAsync();
            await process.WaitForExitAsync();
            if (process.ExitCode != 0) return null;

            using var doc = JsonDocument.Parse(stdout);
            long Get(string name) =>
                doc.RootElement.TryGetProperty(name, out var v) && v.TryGetInt64(out var n) ? n : 0;
            return new StorageInfo(Get("total"), Get("used"), Get("free"), Get("trashed"));
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Google account email/name for a Drive profile, read from the token
    /// rclone already holds. The token is used in memory only, never logged.
    /// </summary>
    public async Task<string?> GetGoogleAccountAsync(string rclonePath, DriveProfile profile)
    {
        if (profile.Provider != CloudProvider.GoogleDrive) return null;
        try
        {
            // Let rclone refresh the token first if it has expired.
            await GetStorageAsync(rclonePath, profile);

            var config = await File.ReadAllTextAsync(RcloneConfigPath);
            var section = $"[{EffectiveRemote(profile)}]";
            var start = config.IndexOf(section, StringComparison.Ordinal);
            if (start < 0) return null;
            var tokenLine = config[start..]
                .Split('\n')
                .FirstOrDefault(l => l.TrimStart().StartsWith("token =", StringComparison.Ordinal));
            if (tokenLine == null) return null;

            using var tokenDoc = JsonDocument.Parse(tokenLine[(tokenLine.IndexOf('{'))..]);
            if (!tokenDoc.RootElement.TryGetProperty("access_token", out var tokenEl))
                return null;
            var token = tokenEl.GetString();
            if (string.IsNullOrEmpty(token)) return null;

            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
            http.DefaultRequestHeaders.Authorization =
                new AuthenticationHeaderValue("Bearer", token);
            var json = await http.GetStringAsync(
                "https://www.googleapis.com/drive/v3/about?fields=user(displayName,emailAddress)");
            using var doc = JsonDocument.Parse(json);
            var user = doc.RootElement.GetProperty("user");
            var email = user.TryGetProperty("emailAddress", out var e) ? e.GetString() : null;
            var name = user.TryGetProperty("displayName", out var n) ? n.GetString() : null;
            return string.IsNullOrEmpty(name) ? email : $"{name} ({email})";
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Mirrors a local folder to the cloud (rclone sync). Returns success.</summary>
    public async Task<bool> SyncBackupAsync(
        string rclonePath, DriveProfile profile, string localFolder, string remoteFolder)
    {
        var info = BaseInfo(rclonePath, profile);
        info.ArgumentList.Add("sync");
        info.ArgumentList.Add(localFolder);
        info.ArgumentList.Add(EffectiveRemote(profile) + ":" + remoteFolder.Trim().Trim('/'));
        info.ArgumentList.Add("--stats");
        info.ArgumentList.Add("5s");
        info.ArgumentList.Add("--stats-log-level");
        info.ArgumentList.Add("NOTICE");

        using var process = Process.Start(info);
        if (process == null) return false;
        PipeOutput(process, profile.Id);
        await process.WaitForExitAsync();
        return process.ExitCode == 0;
    }

    private void PipeOutput(Process process, string profileId)
    {
        void Handle(string? line)
        {
            if (string.IsNullOrWhiteSpace(line)) return;
            TrackTransfer(profileId, line);
            Output?.Invoke(profileId, line);
        }

        process.OutputDataReceived += (_, e) => Handle(e.Data);
        process.ErrorDataReceived += (_, e) => Handle(e.Data);
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
    }

    private void TrackTransfer(string profileId, string line)
    {
        // rclone NOTICE stats look like:
        // "Transferred:  1.234 GiB / 2.345 GiB, 53%, 4.321 MiB/s, ETA 4m32s"
        if (!line.Contains("Transferred:", StringComparison.OrdinalIgnoreCase)) return;

        var wasActive = _transferring.TryGetValue(profileId, out var a) && a;
        var idle = line.Contains(", 0 B/s", StringComparison.OrdinalIgnoreCase) ||
                   line.Contains(", - B/s", StringComparison.OrdinalIgnoreCase) ||
                   line.Contains("100%", StringComparison.Ordinal);
        var active = !idle;

        if (active) _lastTransfer[profileId] = DateTime.Now;
        _transferring[profileId] = active;
        if (wasActive && !active) TransferFinished?.Invoke(profileId);
    }
}
