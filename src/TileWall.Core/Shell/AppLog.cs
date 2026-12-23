using System.Collections.Concurrent;
using System.Collections.Frozen;

namespace TileWall.Core.Shell;

/// <summary>日志等级（C4/F-07）：WARN/ERROR 默认落盘，INFO/TRACE 由开关显式开启。</summary>
public enum AppLogLevel
{
    Trace = -1,
    Info = 0,
    Warn = 1,
    Error = 2,
}

/// <summary>单条日志记录。Timestamp 由引擎在入队时刻打点（非落盘时刻）。</summary>
public sealed record AppLogEntry(DateTimeOffset Timestamp, AppLogLevel Level, string Category, string Message);

/// <summary>日志落地抽象（C4）：默认实现为滚动文件，测试用捕获实现断言内容。</summary>
public interface ILogSink
{
    void Write(AppLogEntry entry);

    /// <summary>把实现侧缓冲刷到介质（如FileStream缓冲）。失败由实现自行吞掉。</summary>
    void Flush();
}

/// <summary>
/// 统一诊断 Trace 过滤器：由单一环境变量 <c>TILEWALL_TRACE=cat1,cat2|*</c> 控制，
/// 过渡期兼容既有分散开关（TILEWALL_TRACE_INPUT / BACKDROP / SETTINGS / TILEWALL_PERF）。
/// </summary>
public sealed class AppLogTraceFilter
{
    public static AppLogTraceFilter None { get; } = new(false, FrozenSet<string>.Empty, "none");
    public static AppLogTraceFilter All { get; } = new(true, FrozenSet<string>.Empty, "*");

    private static readonly FrozenDictionary<string, string[]> GroupAliases =
        new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["input"] = ["Phase2Input", "OwnedDialogInput", "SettingsInput", "EditorHover", "MemberEditorImage", "Phase3Puzzle", "Phase4Tray", "WindowFocus"],
            ["backdrop"] = ["BackdropTransition", "BackdropDiagnostic"],
            ["perf"] = ["ImportSources", "ImportSourcesPerf", "CommitPerformance", "ImageCandidatePerf", "ImagePreparationPerf", "ImportPreviewImagePerf", "WindowsStartImportPerformance", "UnpinTiming", "MemberEditorImage"],
            ["settings"] = ["SettingsInput"],
            ["import"] = ["ImportSources", "ImportSourcesPerf", "ImportPreviewImagePerf", "WindowsStartImportPerformance"],
        }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    private readonly bool _all;
    private readonly FrozenSet<string> _categories;
    private readonly string _description;

    private AppLogTraceFilter(bool all, FrozenSet<string> categories, string description)
    {
        _all = all;
        _categories = categories;
        _description = description;
    }

    public bool IsAnyEnabled => _all || _categories.Count > 0;

    public bool IsEnabled(string? category)
    {
        if (!_all && _categories.Count == 0) return false;
        if (_all) return true;
        return !string.IsNullOrWhiteSpace(category) && _categories.Contains(category);
    }

    public string Describe() => _description;

    public static AppLogTraceFilter Parse(string? specification)
    {
        if (string.IsNullOrWhiteSpace(specification)) return None;
        var categories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var tokens = new List<string>();
        foreach (var raw in specification.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (raw is "*" or "all" or "1") return All;
            tokens.Add(raw);
            if (GroupAliases.TryGetValue(raw, out var expanded))
            {
                foreach (var item in expanded) categories.Add(item);
            }
            categories.Add(raw);
        }
        return categories.Count == 0
            ? None
            : new AppLogTraceFilter(false, categories.ToFrozenSet(StringComparer.OrdinalIgnoreCase), string.Join(',', tokens));
    }

    public static AppLogTraceFilter FromEnvironment(Func<string, string?>? readEnv = null, bool includeTestInput = false)
    {
        readEnv ??= Environment.GetEnvironmentVariable;
        var parts = new List<string>();
        var unified = readEnv("TILEWALL_TRACE");
        if (!string.IsNullOrWhiteSpace(unified)) parts.Add(unified);
        if (includeTestInput || readEnv("TILEWALL_TRACE_INPUT") == "1") parts.Add("input");
        if (readEnv("TILEWALL_TRACE_BACKDROP") == "1") parts.Add("backdrop");
        if (readEnv("TILEWALL_TRACE_SETTINGS") == "1") parts.Add("settings");
        if (readEnv("TILEWALL_PERF") == "1" || readEnv("TILEWALL_PERF_DETAIL") == "1") parts.Add("perf");
        return parts.Count == 0 ? None : Parse(string.Join(',', parts));
    }
}

/// <summary>
/// 日志引擎（C4/F-07）：线程安全队列 + 专用后台写线程。Write 永不抛出（失败路径记录日志时
/// 不得引入新的失败面），未初始化的静态门面同理为无操作。Flush 同步排空队列（测试确定性）。
/// 热路径约束：轮播 tick 等每秒路径不打常规日志，仅失败分支调用。
/// </summary>
public sealed class AppLogEngine : IDisposable
{
    /// <summary>后台写线程的排空轮询间隔。</summary>
    public static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(250);

    private readonly ILogSink _sink;
    private readonly bool _infoEnabled;
    private readonly AppLogTraceFilter _traceFilter;
    private readonly ConcurrentQueue<AppLogEntry> _queue = new();
    private readonly object _gate = new(); // 排空互斥：Flush 与后台线程互斥进入 sink
    private readonly object _lifecycleGate = new(); // 串行化入队与关闭，不受 sink IO 阻塞
    private readonly object _disposeGate = new(); // 并发 Dispose 返回前都等待 sink 释放完成
    private readonly Thread _worker;
    private volatile bool _stopRequested;
    private volatile bool _disposed;

    public AppLogEngine(ILogSink sink, bool infoEnabled = AppLog.InfoEnabledByDefault, AppLogTraceFilter? traceFilter = null)
    {
        ArgumentNullException.ThrowIfNull(sink);
        _sink = sink;
        _infoEnabled = infoEnabled;
        _traceFilter = traceFilter ?? AppLogTraceFilter.None;
        _worker = new Thread(WorkerLoop)
        {
            IsBackground = true, // 进程退出不因日志线程挂起
            Name = "TileWall.AppLog",
        };
        _worker.Start();
    }

    /// <summary>待落盘条数（诊断用）。</summary>
    public int PendingCount => _queue.Count;

    /// <summary>判断某分类是否开启 Trace（用于跳过昂贵的序列化与计时器分配）。</summary>
    public bool IsTraceEnabled(string category) => _traceFilter.IsEnabled(category);

    /// <summary>记一条日志：入队即返回；Info/Trace 受开关抑制。category/message 为空时按占位值兜底，绝不抛出。</summary>
    public void Write(AppLogLevel level, string category, string message) =>
        WriteCore(level, category, message, force: false);

    /// <summary>写入不受默认等级抑制的单条摘要（如进程启动头）。</summary>
    public void WriteHeader(string category, string message) =>
        WriteCore(AppLogLevel.Info, category, message, force: true);

    private void WriteCore(AppLogLevel level, string category, string message, bool force)
    {
        if (!force)
        {
            if (level == AppLogLevel.Info && !_infoEnabled) return;
            if (level == AppLogLevel.Trace && !_traceFilter.IsEnabled(category)) return;
        }

        lock (_lifecycleGate)
        {
            if (_disposed)
            {
                return;
            }

            _queue.Enqueue(new AppLogEntry(
                DateTimeOffset.Now,
                level,
                string.IsNullOrWhiteSpace(category) ? "App" : category,
                message ?? string.Empty));
        }
    }

    /// <summary>同步排空队列到 sink（与后台写线程互斥）；返回时队列已空。</summary>
    public void Flush()
    {
        lock (_gate)
        {
            if (!_disposed)
            {
                DrainCore();
            }
        }
    }

    /// <summary>停止后台线程、排空队列并释放可释放的 sink。本引擎拥有传入 sink 的生命周期。</summary>
    public void Dispose()
    {
        lock (_disposeGate)
        {
            lock (_lifecycleGate)
            {
                if (_disposed)
                {
                    return;
                }

                // Reject new writes before joining the worker. Any write already enqueued
                // is drained below after the worker has stopped.
                _disposed = true;
                _stopRequested = true;
            }

            _worker.Join(); // Never close a sink while a background write could still be in flight.

            lock (_gate)
            {
                DrainCore();
                if (_sink is IDisposable disposableSink)
                {
                    try
                    {
                        disposableSink.Dispose();
                    }
                    catch (Exception)
                    {
                        // Shutdown must not make logging failures escape into the host.
                    }
                }
            }

        }
    }

    private void WorkerLoop()
    {
        while (!_stopRequested)
        {
            Thread.Sleep(PollInterval);
            lock (_gate)
            {
                if (_stopRequested)
                {
                    return;
                }

                DrainCore();
            }
        }
    }

    private void DrainCore()
    {
        var wrote = false;
        while (_queue.TryDequeue(out var entry))
        {
            try
            {
                _sink.Write(entry);
                wrote = true;
            }
            catch (Exception)
            {
                // 单条落地失败丢弃该条：日志绝不反过来杀死调用方
            }
        }

        if (wrote)
        {
            try
            {
                _sink.Flush();
            }
            catch (Exception)
            {
                // 同上
            }
        }
    }
}

/// <summary>进程级日志门面（C4）：UI 各失败路径经此落 WARN/ERROR；未初始化（如测试环境）一律无操作。</summary>
public static class AppLog
{
    /// <summary>INFO 等级默认关（常量开关）：失败链排查只依赖 WARN/ERROR。</summary>
    public const bool InfoEnabledByDefault = false;

    private static readonly object Gate = new();
    private static AppLogEngine? _engine;

    /// <summary>是否已初始化（诊断用）。</summary>
    public static bool IsInitialized
    {
        get
        {
            lock (Gate)
            {
                return _engine is not null;
            }
        }
    }

    /// <summary>初始化（幂等：重复调用释放旧引擎换新）。必须在任何可能失败的装配步骤之前调用。</summary>
    public static void Initialize(ILogSink sink, bool infoEnabled = InfoEnabledByDefault, AppLogTraceFilter? traceFilter = null)
    {
        ArgumentNullException.ThrowIfNull(sink);
        lock (Gate)
        {
            _engine?.Dispose();
            _engine = new AppLogEngine(sink, infoEnabled, traceFilter);
        }
    }

    /// <summary>停止日志后台线程并释放当前引擎的 sink；重复调用及未初始化时均无操作。</summary>
    public static void Shutdown()
    {
        lock (Gate)
        {
            var engine = _engine;
            _engine = null;
            engine?.Dispose();
        }
    }

    /// <summary>排空待落盘条目（退出序列可调用；未初始化时无操作）。</summary>
    public static void Flush()
    {
        lock (Gate)
        {
            _engine?.Flush();
        }
    }

    /// <summary>检查某诊断分类是否启用了 Trace。</summary>
    public static bool IsTraceEnabled(string category)
    {
        lock (Gate)
        {
            return _engine?.IsTraceEnabled(category) == true;
        }
    }

    /// <summary>记 TRACE（默认关：需 TILEWALL_TRACE 或兼容环境变量显式开启）。</summary>
    public static void Trace(string category, string message)
    {
        lock (Gate)
        {
            _engine?.Write(AppLogLevel.Trace, category, message);
        }
    }

    /// <summary>写入不受默认抑制的启动摘要行。</summary>
    public static void WriteHeader(string category, string message)
    {
        lock (Gate)
        {
            _engine?.WriteHeader(category, message);
        }
    }

    /// <summary>记 INFO（默认关：未显式开启时不落盘）。</summary>
    public static void Info(string category, string message)
    {
        lock (Gate)
        {
            _engine?.Write(AppLogLevel.Info, category, message);
        }
    }

    /// <summary>记 WARN（默认落盘）。</summary>
    public static void Warn(string category, string message)
    {
        lock (Gate)
        {
            _engine?.Write(AppLogLevel.Warn, category, message);
        }
    }

    /// <summary>记 ERROR（默认落盘）。</summary>
    public static void Error(string category, string message)
    {
        lock (Gate)
        {
            _engine?.Write(AppLogLevel.Error, category, message);
        }
    }
}
