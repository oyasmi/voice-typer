using System;
using System.IO;
using System.Text;

namespace VoiceTyper.Support;

internal enum LogLevel { Debug, Info, Warn, Error }

/// <summary>
/// 极简文件日志，单 writer + 同步刷盘。
/// 启动时与运行中写入后文件达到 2MB 时，按序号重命名滚动（最多保留
/// <see cref="BackupCount"/> 个备份），总容量上限为 8MB（2MB × (BackupCount + 1)）。
/// 打开或写入失败（例如杀毒软件短暂锁住文件）时暂停写入，<see cref="ReopenDelay"/> 后再试，不会整个进程都没有日志。
/// </summary>
internal static class AppLog
{
    private const long DefaultMaxBytes = 2 * 1024 * 1024; // 2 MB
    private const int BackupCount = 3;
    private static readonly TimeSpan ReopenDelay = TimeSpan.FromMinutes(1);

    private static readonly object _lock = new();
    private static StreamWriter? _writer;
    private static bool _initialized;
    private static string _path = AppConstants.LogFilePath;
    private static long _maxBytes = DefaultMaxBytes;
    /// <summary>写入失败后，<see cref="Environment.TickCount64"/> 到这个时刻之前不再尝试重新打开。</summary>
    private static long _reopenNotBefore;

    public static void Initialize() => Initialize(AppConstants.LogFilePath, DefaultMaxBytes);

    /// <summary>测试入口：指定日志文件路径与滚动阈值。若已初始化则忽略重复调用；需重新指定路径前先调用 <see cref="ResetForTests"/>。</summary>
    internal static void Initialize(string path, long maxBytes)
    {
        lock (_lock)
        {
            if (_initialized) return;
            _path = path;
            _maxBytes = maxBytes;

            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                RotateIfNeeded(path);
                _writer = OpenWriter(path);
            }
            catch (Exception ex)
            {
                // 日志自身故障不能递归写日志，只留一条调试输出；稍后 Write 会再试着打开。
                System.Diagnostics.Debug.WriteLine($"[AppLog] 初始化失败: {ex.Message}");
                _writer = null;
                _reopenNotBefore = Environment.TickCount64 + (long)ReopenDelay.TotalMilliseconds;
            }

            _initialized = true;
        }

        Info("app", $"=== VoiceTyper {AppConstants.Version} 启动 ===");
    }

    /// <summary>测试用：关闭 writer 并回到未初始化状态。</summary>
    internal static void ResetForTests()
    {
        lock (_lock)
        {
            _writer?.Dispose();
            _writer = null;
            _initialized = false;
        }
    }

    private static StreamWriter OpenWriter(string path)
    {
        var fs = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read);
        return new StreamWriter(fs, new UTF8Encoding(false)) { AutoFlush = true };
    }

    public static void Debug(string category, string message) => Write(LogLevel.Debug, category, message);
    public static void Info(string category, string message) => Write(LogLevel.Info, category, message);
    public static void Warn(string category, string message) => Write(LogLevel.Warn, category, message);
    public static void Error(string category, string message) => Write(LogLevel.Error, category, message);
    /// <summary>带完整异常链与调用栈（<see cref="Exception.ToString"/>）：真机问题只能靠日志定位。
    /// 调用栈不含用户文本；会携带响应正文的异常（LLM）在抛出处已脱敏。</summary>
    public static void Error(string category, string message, Exception ex) =>
        Write(LogLevel.Error, category, $"{message}: {ex}");

    private static void Write(LogLevel level, string category, string message)
    {
        if (!_initialized) Initialize();

        var line = string.Format(
            "{0:yyyy-MM-dd HH:mm:ss.fff} [{1,-5}] [{2,-8}] [t{3,-3}] {4}",
            DateTime.Now,
            level.ToString().ToUpperInvariant(),
            category,
            Environment.CurrentManagedThreadId,
            message
        );

        lock (_lock)
        {
            try
            {
                if (_writer is null && !TryReopenLocked()) return;
                _writer!.WriteLine(line);
                // 追加模式下 Position 即文件长度，不产生额外系统调用。
                if (_writer.BaseStream.Position >= _maxBytes) RollWriterLocked();
            }
            catch (Exception ex)
            {
                // 日志故障不能传染到调用方，也不能递归写日志：关闭写入、留一条调试输出，稍后再试。
                System.Diagnostics.Debug.WriteLine($"[AppLog] 写入失败，暂停写日志: {ex.Message}");
                try { _writer?.Dispose(); } catch { /* 已在失败路径，只求关闭 */ }
                _writer = null;
                _reopenNotBefore = Environment.TickCount64 + (long)ReopenDelay.TotalMilliseconds;
            }
        }
    }

    /// <summary>必须在持有 <see cref="_lock"/> 时调用：失败冷却期已过就重新打开日志文件。
    /// 打开失败的异常交给调用方的失败路径（重新进入冷却期）。</summary>
    private static bool TryReopenLocked()
    {
        if (!_initialized || Environment.TickCount64 < _reopenNotBefore) return false;
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        _writer = OpenWriter(_path);
        return true;
    }

    /// <summary>必须在持有 <see cref="_lock"/> 时调用：关闭当前文件、滚动备份、重新打开。</summary>
    private static void RollWriterLocked()
    {
        _writer?.Dispose();
        _writer = null;
        RotateIfNeeded(_path, force: true);
        _writer = OpenWriter(_path);
    }

    private static void RotateIfNeeded(string path, bool force = false)
    {
        try
        {
            if (!File.Exists(path)) return;
            var info = new FileInfo(path);
            if (!force && info.Length < _maxBytes) return;

            for (int i = BackupCount - 1; i >= 1; i--)
            {
                var src = $"{path}.{i}";
                var dst = $"{path}.{i + 1}";
                if (File.Exists(src))
                {
                    if (File.Exists(dst)) File.Delete(dst);
                    File.Move(src, dst);
                }
            }

            var firstBackup = $"{path}.1";
            if (File.Exists(firstBackup)) File.Delete(firstBackup);
            File.Move(path, firstBackup);
        }
        catch (Exception ex)
        {
            // 滚动失败不影响主流程；不能递归写日志，只留调试输出。
            System.Diagnostics.Debug.WriteLine($"[AppLog] 日志滚动失败: {ex.Message}");
        }
    }
}
