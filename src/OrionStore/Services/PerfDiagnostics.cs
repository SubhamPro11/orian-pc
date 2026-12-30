using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Media;

namespace OrionStore.Services;

/// <summary>
/// Lightweight, opt-in performance diagnostics (--perf or ORION_PERF=1).
/// Logs startup, navigation, and UI-thread stalls &gt;50 ms to %LocalAppData%\OrionStore\Logs without personal data.
/// </summary>
public static class PerfDiagnostics
{
    private static readonly long InitTimestamp = Stopwatch.GetTimestamp();
    private static readonly DateTime ProcessStartUtc = GetProcessStartUtcSafe();
    private static readonly object WriteLock = new();
    private static readonly ConcurrentStack<string> ActiveScopes = new();
    private static string? _logFilePath;
    private static DispatcherQueue? _dispatcherQueue;
    private static volatile string _currentPage = "Startup";
    private static bool _firstFrameLogged;
    private static bool _firstCatalogLogged;
    private static string? _pendingNavPage;
    private static long _pendingNavStartTicks;
    private static long _lastRenderTicks;
    private static Thread? _watchdogThread;
    private static volatile bool _watchdogStop;

    public static bool IsEnabled { get; } = CheckEnabled();

    private static bool CheckEnabled()
    {
        try
        {
            var env = Environment.GetEnvironmentVariable("ORION_PERF");
            if (string.Equals(env, "1", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(env, "true", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            foreach (var arg in Environment.GetCommandLineArgs())
            {
                if (arg.Equals("--perf", StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }
        catch
        {
            // Ignore environment inspection errors
        }
        return false;
    }

    private static DateTime GetProcessStartUtcSafe()
    {
        try
        {
            return Process.GetCurrentProcess().StartTime.ToUniversalTime();
        }
        catch
        {
            return DateTime.UtcNow;
        }
    }

    public static double ElapsedFromProcessStartMs =>
        (DateTime.UtcNow - ProcessStartUtc).TotalMilliseconds;

    public static double ElapsedFromInitMs =>
        (Stopwatch.GetTimestamp() - InitTimestamp) * 1000.0 / Stopwatch.Frequency;

    public static void Initialize()
    {
        if (!IsEnabled) return;
        try
        {
            var dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "OrionStore",
                "Logs");
            Directory.CreateDirectory(dir);
            _logFilePath = Path.Combine(dir, $"perf_{DateTime.UtcNow:yyyyMMdd_HHmmss}.log");
            WriteLine($"PERF_START process_to_init_ms={ElapsedFromProcessStartMs:F1}");
        }
        catch
        {
            // Never crash on diagnostics
        }
    }

    public static void AttachUI(DispatcherQueue dispatcherQueue)
    {
        if (!IsEnabled) return;
        _dispatcherQueue = dispatcherQueue;
        _lastRenderTicks = Stopwatch.GetTimestamp();

        CompositionTarget.Rendering += OnCompositionRendering;

        if (_watchdogThread == null)
        {
            _watchdogStop = false;
            _watchdogThread = new Thread(WatchdogLoop)
            {
                IsBackground = true,
                Name = "OrionPerfWatchdog"
            };
            _watchdogThread.Start();
        }
    }

    public static void Shutdown()
    {
        _watchdogStop = true;
        if (!IsEnabled) return;
        try
        {
            CompositionTarget.Rendering -= OnCompositionRendering;
            var proc = Process.GetCurrentProcess();
            WriteLine($"PERF_END working_set_mb={proc.WorkingSet64 / (1024.0 * 1024.0):F1} private_mb={proc.PrivateMemorySize64 / (1024.0 * 1024.0):F1}");
        }
        catch
        {
            // Ignore
        }
    }

    public static void MarkFirstCatalogContent(int appCount)
    {
        if (!IsEnabled || _firstCatalogLogged) return;
        _firstCatalogLogged = true;
        WriteLine($"FIRST_CATALOG_CONTENT proc_ms={ElapsedFromProcessStartMs:F1} init_ms={ElapsedFromInitMs:F1} apps={appCount}");
    }

    public static void BeginNavigation(string pageName)
    {
        if (!IsEnabled) return;
        _currentPage = pageName;
        _pendingNavPage = pageName;
        _pendingNavStartTicks = Stopwatch.GetTimestamp();
        WriteLine($"NAV_START page={pageName}");
    }

    public static void LogEvent(string name, string detail = "")
    {
        if (!IsEnabled) return;
        var extra = string.IsNullOrEmpty(detail) ? string.Empty : $" {detail}";
        WriteLine($"EVENT name={name} proc_ms={ElapsedFromProcessStartMs:F1}{extra}");
    }

    public static ScopeToken Scope(string name, bool alwaysLog = false)
    {
        if (!IsEnabled) return default;
        ActiveScopes.Push(name);
        return new ScopeToken(name, Stopwatch.GetTimestamp(), alwaysLog);
    }

    private static void OnCompositionRendering(object? sender, object e)
    {
        var now = Stopwatch.GetTimestamp();
        if (!_firstFrameLogged)
        {
            _firstFrameLogged = true;
            WriteLine($"FIRST_VISIBLE_FRAME proc_ms={ElapsedFromProcessStartMs:F1} init_ms={ElapsedFromInitMs:F1}");
        }

        if (_pendingNavPage != null)
        {
            var navMs = (now - _pendingNavStartTicks) * 1000.0 / Stopwatch.Frequency;
            WriteLine($"NAV_RENDERED page={_pendingNavPage} duration_ms={navMs:F1}");
            _pendingNavPage = null;
        }

        var gapMs = (now - _lastRenderTicks) * 1000.0 / Stopwatch.Frequency;
        if (gapMs > 50.0 && _lastRenderTicks > 0)
        {
            // Only log frame gaps when a scope or navigation was active, or >100ms while rendering
            if (!ActiveScopes.IsEmpty || gapMs > 100.0)
            {
                var scope = string.Join(" <- ", ActiveScopes.ToArray());
                WriteLine($"RENDER_GAP gap_ms={gapMs:F1} page={_currentPage} scopes=\"{scope}\"");
            }
        }
        _lastRenderTicks = now;
    }

    private static void WatchdogLoop()
    {
        while (!_watchdogStop)
        {
            Thread.Sleep(20);
            if (_watchdogStop) break;
            var dq = _dispatcherQueue;
            if (dq == null) continue;

            using var signaled = new ManualResetEventSlim(false);
            var enqueuedTicks = Stopwatch.GetTimestamp();
            string? capturedScope = null;

            bool queued = dq.TryEnqueue(DispatcherQueuePriority.Normal, () =>
            {
                signaled.Set();
            });

            if (!queued) continue;

            if (!signaled.Wait(50))
            {
                capturedScope = string.Join(" <- ", ActiveScopes.ToArray());
                signaled.Wait(5000);
                var stallMs = (Stopwatch.GetTimestamp() - enqueuedTicks) * 1000.0 / Stopwatch.Frequency;
                if (stallMs > 50.0)
                {
                    var stack = Environment.StackTrace.Replace("\r", " ").Replace("\n", " | ");
                    if (string.IsNullOrWhiteSpace(capturedScope))
                    {
                        capturedScope = $"UI_BUSY(watchdog_stack_unavailable_on_coreclr; page={_currentPage})";
                    }
                    WriteLine($"UI_STALL stall_ms={stallMs:F1} page={_currentPage} scopes=\"{capturedScope}\"");
                    _ = stack;
                }
            }
        }
    }

    private static void WriteLine(string line)
    {
        if (string.IsNullOrEmpty(_logFilePath)) return;
        try
        {
            lock (WriteLock)
            {
                File.AppendAllText(_logFilePath, $"[{DateTime.UtcNow:HH:mm:ss.fff}] {line}{Environment.NewLine}");
            }
        }
        catch
        {
            // Ignore logging errors
        }
    }

    public readonly struct ScopeToken : IDisposable
    {
        private readonly string? _name;
        private readonly long _startTicks;
        private readonly bool _alwaysLog;

        internal ScopeToken(string name, long startTicks, bool alwaysLog = false)
        {
            _name = name;
            _startTicks = startTicks;
            _alwaysLog = alwaysLog;
        }

        public void Dispose()
        {
            if (_name == null) return;
            ActiveScopes.TryPop(out _);
            var ms = (Stopwatch.GetTimestamp() - _startTicks) * 1000.0 / Stopwatch.Frequency;
            if (_alwaysLog || ms > 15.0)
            {
                WriteLine($"SCOPE name={_name} duration_ms={ms:F1} page={_currentPage}");
            }
        }
    }
}
