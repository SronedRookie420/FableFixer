using System.Diagnostics;
using System.IO;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace FableFixer;

/// <summary>
/// Thread-safe real-time logger with persistent session log files and export/copy helpers.
/// </summary>
public sealed class LogService
{
    private readonly object _sync = new();
    private readonly List<LogEntry> _entries = new();
    private readonly string _sessionLogPath;

    public event Action<LogEntry>? EntryAdded;
    public event Action? Cleared;

    public string SessionLogPath => _sessionLogPath;

    public LogService()
    {
        string logDir = Path.Combine(AppMetadata.GetAppDataDirectory(), "Logs");
        _sessionLogPath = Path.Combine(logDir, $"FableFixer_{DateTime.Now:yyyyMMdd_HHmmss}.log");

        try
        {
            Directory.CreateDirectory(logDir);
            PruneOldLogs(logDir, keepLatest: 15);
            File.WriteAllText(_sessionLogPath, BuildDiagnosticHeader(), Encoding.UTF8);
        }
        catch
        {
            // Never fail app startup if the log directory cannot be created.
        }
    }

    public void Info(string message) => Log(LogLevel.Info, message);
    public void Success(string message) => Log(LogLevel.Success, message);
    public void Warn(string message) => Log(LogLevel.Warning, message);
    public void Debug(string message) => Log(LogLevel.Debug, message);

    public void Error(string message, Exception? ex = null)
    {
        string full = ex == null
            ? message
            : $"{message} — {ex.GetType().Name}: {ex.Message}";
        Log(LogLevel.Error, full);
    }

    public void Log(LogLevel level, string message)
    {
        if (string.IsNullOrWhiteSpace(message))
            return;

        LogEntry entry = new()
        {
            Timestamp = DateTime.Now,
            Level = level,
            Message = message.TrimEnd()
        };

        lock (_sync)
        {
            _entries.Add(entry);
            try
            {
                File.AppendAllText(_sessionLogPath, entry.FormattedLine + Environment.NewLine, Encoding.UTF8);
            }
            catch
            {
                // Ignore transient file lock or disk errors during logging.
            }
        }

        EntryAdded?.Invoke(entry);
    }

    public IReadOnlyList<LogEntry> GetSnapshot()
    {
        lock (_sync)
        {
            return _entries.ToList();
        }
    }

    public string GetAllText()
    {
        lock (_sync)
        {
            StringBuilder sb = new(_entries.Count * 96);
            foreach (LogEntry entry in _entries)
            {
                sb.AppendLine(entry.FormattedLine);
            }
            return sb.ToString();
        }
    }

    public async Task ExportToFileAsync(string destinationPath)
    {
        string content = BuildDiagnosticHeader() + Environment.NewLine + GetAllText();
        string? dir = Path.GetDirectoryName(destinationPath);
        if (!string.IsNullOrWhiteSpace(dir))
            Directory.CreateDirectory(dir);

        await File.WriteAllTextAsync(destinationPath, content, Encoding.UTF8);
    }

    public void Clear()
    {
        lock (_sync)
        {
            _entries.Clear();
        }
        Cleared?.Invoke();
    }

    public static bool IsRunningAsAdministrator()
    {
        try
        {
            using WindowsIdentity identity = WindowsIdentity.GetCurrent();
            WindowsPrincipal principal = new(identity);
            return principal.IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    private static string BuildDiagnosticHeader()
    {
        StringBuilder sb = new();
        sb.AppendLine("======================================================================");
        sb.AppendLine($"  {AppMetadata.AppName} v{AppMetadata.Version} by {AppMetadata.Author}");
        sb.AppendLine($"  Started : {DateTime.Now:yyyy-MM-dd HH:mm:ss zzz}");
        sb.AppendLine($"  OS      : {Environment.OSVersion.VersionString} (64-bit OS: {Environment.Is64BitOperatingSystem})");
        sb.AppendLine($"  Runtime : .NET {Environment.Version}");
        sb.AppendLine($"  Admin   : {(IsRunningAsAdministrator() ? "Yes (Elevated)" : "No")}");
        sb.AppendLine("======================================================================");
        return sb.ToString();
    }

    private static void PruneOldLogs(string logDir, int keepLatest)
    {
        try
        {
            List<FileInfo> files = new DirectoryInfo(logDir)
                .GetFiles("FableFixer_*.log")
                .OrderByDescending(f => f.CreationTimeUtc)
                .ToList();

            for (int i = keepLatest; i < files.Count; i++)
            {
                try { files[i].Delete(); } catch { }
            }
        }
        catch
        {
            // Safe to ignore cleanup errors.
        }
    }
}

/// <summary>
/// Persists user settings atomically to %APPDATA%\FableFixer\settings.json.
/// </summary>
public sealed class SettingsService
{
    private readonly object _sync = new();
    private readonly LogService _log;
    private readonly string _settingsPath;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public string SettingsPath => _settingsPath;

    public SettingsService(LogService log)
    {
        _log = log;
        _settingsPath = Path.Combine(AppMetadata.GetAppDataDirectory(), "settings.json");
    }

    public UserSettings Load()
    {
        lock (_sync)
        {
            try
            {
                if (!File.Exists(_settingsPath))
                    return new UserSettings();

                string json = File.ReadAllText(_settingsPath, Encoding.UTF8);
                UserSettings? parsed = JsonSerializer.Deserialize<UserSettings>(json, JsonOptions);
                return parsed ?? new UserSettings();
            }
            catch (Exception ex)
            {
                _log.Warn($"Could not read saved settings ({ex.Message}); using defaults.");
                return new UserSettings();
            }
        }
    }

    public void Save(UserSettings settings)
    {
        lock (_sync)
        {
            try
            {
                string? dir = Path.GetDirectoryName(_settingsPath);
                if (!string.IsNullOrWhiteSpace(dir))
                    Directory.CreateDirectory(dir);

                string tempPath = _settingsPath + ".tmp";
                string json = JsonSerializer.Serialize(settings, JsonOptions);
                File.WriteAllText(tempPath, json, Encoding.UTF8);
                File.Move(tempPath, _settingsPath, overwrite: true);
            }
            catch (Exception ex)
            {
                _log.Warn($"Could not save settings to disk: {ex.Message}");
            }
        }
    }
}

/// <summary>
/// Safe shell & formatting helpers shared across services and UI windows.
/// </summary>
public static class ShellHelper
{
    public static bool OpenUrl(string url, LogService? log = null)
    {
        if (!AppMetadata.IsConfiguredUrl(url))
        {
            log?.Warn($"Cannot open invalid URL: '{url}'");
            return false;
        }

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = url.Trim(),
                UseShellExecute = true
            });
            return true;
        }
        catch (Exception ex)
        {
            log?.Error($"Failed to open URL '{url}'", ex);
            return false;
        }
    }

    public static bool OpenFolder(string folderPath, bool createIfMissing = false, LogService? log = null)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(folderPath))
                return false;

            if (createIfMissing && !Directory.Exists(folderPath))
                Directory.CreateDirectory(folderPath);

            if (!Directory.Exists(folderPath))
            {
                log?.Warn($"Folder does not exist yet: {folderPath}");
                return false;
            }

            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"\"{folderPath}\"",
                UseShellExecute = true
            });
            return true;
        }
        catch (Exception ex)
        {
            log?.Error($"Failed to open folder '{folderPath}'", ex);
            return false;
        }
    }

    public static string FormatBytes(long bytes)
    {
        if (bytes < 0) bytes = 0;
        if (bytes < 1024) return $"{bytes} B";
        double kb = bytes / 1024.0;
        if (kb < 1024) return $"{kb:F1} KB";
        double mb = kb / 1024.0;
        if (mb < 1024) return $"{mb:F2} MB";
        double gb = mb / 1024.0;
        return $"{gb:F2} GB";
    }
}