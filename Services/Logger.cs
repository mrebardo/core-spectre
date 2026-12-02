using System;
using System.IO;

namespace CoreSpectre.Services;

public enum LogLevel
{
    Debug,
    Info,
    Warning,
    Error
}

public static class Logger
{
    private static readonly object _lock = new();
    private static readonly string _logDir;
    private static readonly string _appLogFile;
    private static readonly string _crashLogFile;
    private const long MaxLogSizeBytes = 1024 * 1024; // 1 MB
    private static long _appLogBytes = -1;
    private static long _crashLogBytes = -1;

    static Logger()
    {
        _logDir = AppContext.GetData("CoreSpectre.LogDirectory") as string ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "CoreSpectre",
            "logs");
        bool isWorker = Environment.GetCommandLineArgs().Contains("--elevated-worker", StringComparer.OrdinalIgnoreCase);
        _appLogFile = Path.Combine(_logDir, isWorker ? "worker.log" : "app.log");
        _crashLogFile = Path.Combine(_logDir, isWorker ? "worker_crash_log.txt" : "crash_log.txt");

        try
        {
            Directory.CreateDirectory(_logDir);
        }
        catch { }
    }

    public static string LogDirectory => _logDir;
    public static string AppLogFilePath => _appLogFile;
    public static string CrashLogFilePath => _crashLogFile;

    public static void Debug(string message) => Log(LogLevel.Debug, message);
    public static void Info(string message) => Log(LogLevel.Info, message);
    public static void Warn(string message) => Log(LogLevel.Warning, message);
    public static void Error(string message, Exception? ex = null)
    {
        string text = ex != null ? $"{message} | Exception: {ex.GetType().Name}: {ex.Message}\n{ex.StackTrace}" : message;
        Log(LogLevel.Error, text);
    }

    public static void Log(LogLevel level, string message)
    {
        lock (_lock)
        {
            try
            {
                RotateIfNeeded(_appLogFile, ref _appLogBytes);
                string entry = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] [{level.ToString().ToUpperInvariant(),-7}] [T{Environment.CurrentManagedThreadId}] {message}{Environment.NewLine}";
                File.AppendAllText(_appLogFile, entry);
                _appLogBytes += System.Text.Encoding.UTF8.GetByteCount(entry);
            }
            catch
            {
                // Never throw from logger
            }
        }
    }

    public static void LogCrash(string message, Exception? ex = null)
    {
        lock (_lock)
        {
            try
            {
                RotateIfNeeded(_crashLogFile, ref _crashLogBytes);
                var sb = new System.Text.StringBuilder();
                sb.AppendLine($"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] CRASH: {message}");
                var cur = ex;
                int depth = 0;
                while (cur != null)
                {
                    sb.AppendLine($"--- Exception Level {depth} ---");
                    sb.AppendLine($"Type: {cur.GetType().FullName}");
                    sb.AppendLine($"Message: {cur.Message}");
                    sb.AppendLine($"StackTrace:\n{cur.StackTrace}");
                    cur = cur.InnerException;
                    depth++;
                }
                sb.AppendLine();
                string payload = sb.ToString();
                File.AppendAllText(_crashLogFile, payload);
                _crashLogBytes += System.Text.Encoding.UTF8.GetByteCount(payload);
            }
            catch { }
        }
    }

    private static void RotateIfNeeded(string filePath, ref long trackedBytes)
    {
        try
        {
            if (trackedBytes < 0)
            {
                trackedBytes = File.Exists(filePath) ? new FileInfo(filePath).Length : 0;
            }

            if (trackedBytes >= MaxLogSizeBytes)
            {
                if (File.Exists(filePath))
                {
                    string oldPath = filePath + ".old";
                    if (File.Exists(oldPath))
                    {
                        File.Delete(oldPath);
                    }
                    File.Move(filePath, oldPath);
                }
                trackedBytes = 0;
            }
        }
        catch { }
    }
}
