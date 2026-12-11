using System.Diagnostics;
using System.IO;
using Microsoft.Win32;

namespace CloudDriveLauncher.Services;

/// <summary>
/// Thin, safe wrapper around rclone.
///
/// Safety rules this class follows (learned from the old build):
///  - It only ever stops the rclone process it started itself.
///    No `taskkill /IM rclone.exe`, no killing Explorer,
///    no `net use * /delete` wiping every network drive.
///  - The Google client secret is passed through environment
///    variables, never on the command line where other programs
///    can read it from the process list.
///  - Deleted files go to Google Drive trash (no --drive-use-trash=false).
/// </summary>
public sealed class RcloneService
{
    private Process? _mountProcess;

    public event Action<string>? Output;
    public bool IsMounted => _mountProcess is { HasExited: false };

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

    public bool HasAccount =>
        File.Exists(RcloneConfigPath) &&
        File.ReadAllText(RcloneConfigPath).Contains("[gdrive]");

    private ProcessStartInfo BaseInfo(string rclonePath, AppSettings settings)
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

        // Custom Google API credentials travel via the environment,
        // not the command line.
        if (!string.IsNullOrWhiteSpace(settings.ClientId))
            info.Environment["RCLONE_DRIVE_CLIENT_ID"] = settings.ClientId.Trim();
        var secret = settings.GetClientSecret();
        if (!string.IsNullOrWhiteSpace(secret))
            info.Environment["RCLONE_DRIVE_CLIENT_SECRET"] = secret;

        return info;
    }

    /// <summary>Runs the browser sign-in flow that creates the gdrive remote.</summary>
    public async Task<bool> ConnectAccountAsync(string rclonePath, AppSettings settings)
    {
        Directory.CreateDirectory(SettingsStore.AppDataDir);
        var info = BaseInfo(rclonePath, settings);
        info.ArgumentList.Add("config");
        info.ArgumentList.Add("create");
        info.ArgumentList.Add("gdrive");
        info.ArgumentList.Add("drive");
        info.ArgumentList.Add("scope");
        info.ArgumentList.Add("drive");

        using var process = Process.Start(info);
        if (process == null) return false;
        PipeOutput(process);
        await process.WaitForExitAsync();
        return process.ExitCode == 0 && HasAccount;
    }

    public bool Mount(string rclonePath, AppSettings settings)
    {
        if (IsMounted) return true;
        Directory.CreateDirectory(SettingsStore.AppDataDir);
        Directory.CreateDirectory(settings.CachePath);

        var info = BaseInfo(rclonePath, settings);
        foreach (var arg in new[]
                 {
                     "mount", "gdrive:", settings.DriveLetter,
                     "--volname", "Google Drive",
                     "--vfs-cache-mode", "full",
                     "--vfs-cache-max-size", settings.CacheSize,
                     "--vfs-cache-max-age", "72h",
                     "--vfs-write-back", "30s",
                     "--cache-dir", settings.CachePath,
                     "--dir-cache-time", "1000h",
                     "--poll-interval", "15s",
                     "--attr-timeout", "10m",
                     "--transfers", "4",
                     "--checkers", "8",
                     "--stats", "2s",
                     "--stats-log-level", "NOTICE",
                 })
            info.ArgumentList.Add(arg);

        _mountProcess = Process.Start(info);
        if (_mountProcess == null) return false;
        PipeOutput(_mountProcess);
        _mountProcess.EnableRaisingEvents = true;
        _mountProcess.Exited += (_, _) => Output?.Invoke("Drive unmounted.");
        return true;
    }

    /// <summary>Stops only the mount this app started. Nothing else is touched.</summary>
    public void Unmount()
    {
        if (_mountProcess is { HasExited: false } process)
        {
            try { process.Kill(entireProcessTree: true); }
            catch { /* already gone */ }
        }
        _mountProcess = null;
    }

    private void PipeOutput(Process process)
    {
        process.OutputDataReceived += (_, e) =>
        {
            if (!string.IsNullOrWhiteSpace(e.Data)) Output?.Invoke(e.Data);
        };
        process.ErrorDataReceived += (_, e) =>
        {
            if (!string.IsNullOrWhiteSpace(e.Data)) Output?.Invoke(e.Data);
        };
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
    }
}
