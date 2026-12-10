using System.Collections.Concurrent;
using System.Text;

namespace OpenGamepadCompanion.Core.Diagnostics;

public static class OrbitLogger
{
    private const int MaxQueueSize = 2048;
    private const long MaxLogBytes = 2L * 1024 * 1024;

    private static readonly object LifecycleLock = new();
    private static readonly ConcurrentQueue<string> Queue = new();
    private static readonly AutoResetEvent WakeEvent = new(false);

    private static Thread? _writerThread;
    private static volatile bool _running;
    private static volatile bool _initialized;
    private static int _queuedCount;
    private static string? _logDir;

    public static string? LogFilePath { get; private set; }

    public static void Initialize(string logDirectory)
    {
        if (string.IsNullOrWhiteSpace(logDirectory))
            return;

        string fullDir = Path.GetFullPath(logDirectory);
        string targetPath = Path.Combine(fullDir, "orbit.log");

        lock (LifecycleLock)
        {
            if (_initialized && string.Equals(LogFilePath, targetPath, StringComparison.OrdinalIgnoreCase))
                return;

            if (_initialized)
                ShutdownInternal();

            Directory.CreateDirectory(fullDir);
            _logDir = fullDir;
            LogFilePath = targetPath;
            _running = true;
            _initialized = true;

            _writerThread = new Thread(WriterLoop)
            {
                Name = "Orbit.Logger",
                IsBackground = true,
                Priority = ThreadPriority.BelowNormal
            };
            _writerThread.Start();
        }
    }

    public static void Shutdown()
    {
        lock (LifecycleLock)
        {
            ShutdownInternal();
        }
    }

    private static void ShutdownInternal()
    {
        if (!_initialized)
            return;

        _running = false;
        _initialized = false;
        WakeEvent.Set();
        try { _writerThread?.Join(500); } catch { }
        _writerThread = null;

        // Drain any remaining entries synchronously on shutdown
        DrainQueue();
    }

    public static void Info(string tag, string message) => Enqueue("INFO", tag, message, null);
    public static void Warn(string tag, string message) => Enqueue("WARN", tag, message, null);
    public static void Error(string tag, string message, Exception? ex = null) => Enqueue("ERROR", tag, message, ex);

    private static void Enqueue(string level, string tag, string message, Exception? ex)
    {
        if (!_initialized)
            return;

        if (Volatile.Read(ref _queuedCount) >= MaxQueueSize)
            return;

        string timestamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff");
        string line = ex == null
            ? $"[{timestamp}] [{level}] [{tag}] {message}"
            : $"[{timestamp}] [{level}] [{tag}] {message} | {ex.GetType().Name}: {ex.Message}\n{ex.StackTrace}";

        Queue.Enqueue(line);
        Interlocked.Increment(ref _queuedCount);
        WakeEvent.Set();
    }

    private static void WriterLoop()
    {
        while (_running)
        {
            WakeEvent.WaitOne(250);
            DrainQueue();
        }
        DrainQueue();
    }

    private static void DrainQueue()
    {
        if (Queue.IsEmpty)
            return;

        string? logPath = LogFilePath;
        if (string.IsNullOrEmpty(logPath))
        {
            while (Queue.TryDequeue(out _))
                Interlocked.Decrement(ref _queuedCount);
            return;
        }

        var sb = new StringBuilder();
        while (Queue.TryDequeue(out string? line))
        {
            Interlocked.Decrement(ref _queuedCount);
            sb.AppendLine(line);
        }

        if (sb.Length == 0)
            return;

        try
        {
            if (_logDir != null)
                Directory.CreateDirectory(_logDir);

            var fi = new FileInfo(logPath);
            if (fi.Exists && fi.Length >= MaxLogBytes)
            {
                string backupPath = logPath + ".1";
                File.Move(logPath, backupPath, overwrite: true);
            }

            File.AppendAllText(logPath, sb.ToString(), Encoding.UTF8);
        }
        catch
        {
            // Never throw from background logger
        }
    }
}
