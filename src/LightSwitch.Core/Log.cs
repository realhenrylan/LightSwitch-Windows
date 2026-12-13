using System.Text;

namespace LightSwitch.Core;

/// <summary>
/// Tiny append-only log with a single rotation and cross-process mutex
/// synchronization so the daemon and settings processes can log safely.
/// </summary>
public static class Log
{
    public const string MutexName = @"Local\LightSwitch.Log";
    private const int MutexTimeoutMs = 200;
    private const long MaxBytes = 512 * 1024;
    private static readonly object Gate = new();
    private static readonly Encoding Utf8NoBom = new UTF8Encoding(false);
    private static Mutex? s_crossProcessMutex;
    private static string? _path;
    private static string? _processTag;

    public static void Initialize(string? path = null, string? processTag = null)
    {
        lock (Gate)
        {
            _path = path ?? AppPaths.LogPath;
            _processTag = string.IsNullOrWhiteSpace(processTag) ? null : processTag.Trim();
            var dir = System.IO.Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            EnsureMutex();
        }
    }

    public static void Info(string message) => Write("INFO", message);

    public static void Warn(string message) => Write("WARN", message);

    public static void Error(string message, Exception? exception = null) =>
        Write("ERROR", exception is null ? message : $"{message}{Environment.NewLine}{exception}");

    private static void Write(string level, string message)
    {
        if (_path is null)
        {
            return;
        }

        try
        {
            lock (Gate)
            {
                var mutex = EnsureMutex();
                var acquired = false;
                try
                {
                    if (mutex is not null)
                    {
                        try
                        {
                            acquired = mutex.WaitOne(MutexTimeoutMs);
                        }
                        catch (AbandonedMutexException)
                        {
                            // A previous holder exited abruptly; this thread now owns the mutex.
                            acquired = true;
                        }

                        if (!acquired)
                        {
                            // Avoid deadlocking or corrupting an in-flight rotation if another holder stalled.
                            return;
                        }
                    }

                    RotateIfNeeded(_path);
                    var tagPrefix = _processTag is null ? string.Empty : $"[{_processTag}] ";
                    var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {tagPrefix}[{level}] {message}{Environment.NewLine}";
                    File.AppendAllText(_path, line, Utf8NoBom);
                }
                finally
                {
                    if (acquired && mutex is not null)
                    {
                        try
                        {
                            mutex.ReleaseMutex();
                        }
                        catch
                        {
                            // Ignore release failures on shutdown.
                        }
                    }
                }
            }
        }
        catch
        {
            // Logging must never take the app down.
        }
    }

    private static Mutex? EnsureMutex()
    {
        if (s_crossProcessMutex is not null)
        {
            return s_crossProcessMutex;
        }

        try
        {
            s_crossProcessMutex = new Mutex(initiallyOwned: false, MutexName);
        }
        catch
        {
            s_crossProcessMutex = null;
        }

        return s_crossProcessMutex;
    }

    private static void RotateIfNeeded(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length < MaxBytes)
            {
                return;
            }

            var old = path + ".old";
            File.Move(path, old, overwrite: true);
        }
        catch
        {
            // If rotation fails we keep appending; a large log is harmless.
        }
    }
}
