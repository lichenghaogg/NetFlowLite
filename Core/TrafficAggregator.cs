using System.Collections.Concurrent;
using System.Globalization;
using NetFlowLite.Models;

namespace NetFlowLite.Core;

public sealed record TrafficAlertEvent(
    DateTime TimestampUtc,
    string Category,
    string Title,
    string Message,
    string DisplayName,
    string ProcessName,
    string ExecutablePath,
    bool IsWarning)
{
    public AlertRecord ToRecord() => new()
    {
        TimestampUtc = TimestampUtc,
        Category = Category,
        Title = Title,
        Message = Message,
        DisplayName = DisplayName,
        ProcessName = ProcessName,
        ExecutablePath = ExecutablePath,
        IsWarning = IsWarning
    };
}

public sealed class TrafficDisplayItem
{
    public string RowKey { get; init; } = string.Empty;
    public string AppKey { get; init; } = string.Empty;
    public int? Pid { get; init; }
    public string PidLabel { get; init; } = string.Empty;
    public string ProcessName { get; init; } = string.Empty;
    public string DisplayName { get; init; } = string.Empty;
    public string ExecutablePath { get; init; } = string.Empty;
    public long UploadSpeedBps { get; init; }
    public long DownloadSpeedBps { get; init; }
    public long TotalSpeedBps => UploadSpeedBps + DownloadSpeedBps;
    public long PeriodUploadBytes { get; init; }
    public long PeriodDownloadBytes { get; init; }
    public long PeriodTotalBytes => PeriodUploadBytes + PeriodDownloadBytes;
    public bool IsActiveNow => UploadSpeedBps > 0 || DownloadSpeedBps > 0;
}

public sealed class LiveTrafficSnapshot
{
    public string CurrentDate { get; init; } = string.Empty;
    public long TotalUploadSpeedBps { get; init; }
    public long TotalDownloadSpeedBps { get; init; }
    public long TodayTotalUploadBytes { get; init; }
    public long TodayTotalDownloadBytes { get; init; }
    public int ActiveProcessCount { get; init; }
    public IReadOnlyList<TrafficDisplayItem> Items { get; init; } = Array.Empty<TrafficDisplayItem>();
}

/// <summary>
/// 线程安全的实时流量聚合器：负责批量无锁原子累计、锁外进程解析、每秒速率结算、按日汇总、跨日切换、波形缓冲与异常告警检测。
/// </summary>
public sealed class TrafficAggregator
{
    public const int SparklineCapacity = 45;

    private static readonly Func<int, PidCounter> PidCounterFactory = static pid => new PidCounter(pid);

    private sealed class PidCounter
    {
        public readonly string RowKey;
        public readonly string PidLabel;
        public long PendingUpload;
        public long PendingDownload;
        public long SessionUpload;
        public long SessionDownload;
        public long LastUploadSpeed;
        public long LastDownloadSpeed;
        public DateTime LastActiveUtc;
        public ProcessMetadata? CachedMeta;

        public PidCounter(int pid)
        {
            PidLabel = pid.ToString(CultureInfo.InvariantCulture);
            RowKey = "pid:" + PidLabel;
        }
    }

    private readonly struct TickSample
    {
        public readonly int Pid;
        public readonly PidCounter Counter;
        public readonly long DeltaUp;
        public readonly long DeltaDown;
        public readonly ProcessMetadata? ResolvedMeta;

        public TickSample(int pid, PidCounter counter, long deltaUp, long deltaDown, ProcessMetadata? resolvedMeta)
        {
            Pid = pid;
            Counter = counter;
            DeltaUp = deltaUp;
            DeltaDown = deltaDown;
            ResolvedMeta = resolvedMeta;
        }
    }

    private sealed class AlertTracker
    {
        public int SustainedUploadSeconds;
        public int SustainedDownloadSeconds;
        public DateTime LastSpeedAlertUtc;
        public bool DailyTotalAlerted;
    }

    private readonly ProcessInfoCache _processCache;
    private readonly ConcurrentDictionary<int, PidCounter> _pidCounters = new();
    private readonly Dictionary<string, DailyAppEntry> _todayApps = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, AlertTracker> _alertTrackers = new(StringComparer.OrdinalIgnoreCase);
    private readonly long[] _upSpeedRing = new long[SparklineCapacity];
    private readonly long[] _downSpeedRing = new long[SparklineCapacity];
    private readonly object _sync = new();

    // 复用的单 Tick 暂存集合（减少每秒临时集合堆分配）
    private readonly List<TickSample> _tickSamples = new(64);
    private readonly Dictionary<string, (long UpBps, long DownBps, int ActivePids)> _appSpeedMap = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (long Up, long Down)> _sessionTotalsByApp = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<int> _activePidSet = new();

    private DateTime _currentLocalDate;
    private string _currentDate;
    private DateTime _lastTickUtc = DateTime.UtcNow;
    private int _ringHead;
    private int _ticksUntilCleanup = 60;
    private volatile bool _isDirty;

    public event Action<TrafficAlertEvent>? AlertTriggered;
    public event Action<string, DailyTrafficFile>? DayRolledOver;

    public TrafficAggregator(ProcessInfoCache processCache)
    {
        _processCache = processCache;
        _currentLocalDate = DateTime.Today;
        _currentDate = _currentLocalDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    }

    public bool IsDirty => _isDirty;

    public string CurrentDate
    {
        get
        {
            lock (_sync)
            {
                return _currentDate;
            }
        }
    }

    /// <summary>
    /// 启动时加载当日已保存的历史流量，避免重启后清零。
    /// </summary>
    public void LoadTodayHistory(DailyTrafficFile? existing)
    {
        if (existing == null || existing.Apps.Count == 0)
            return;

        lock (_sync)
        {
            foreach (var kv in existing.Apps)
            {
                _todayApps[kv.Key] = new DailyAppEntry
                {
                    AppKey = kv.Value.AppKey,
                    ProcessName = kv.Value.ProcessName,
                    DisplayName = kv.Value.DisplayName,
                    ExecutablePath = kv.Value.ExecutablePath,
                    UploadBytes = kv.Value.UploadBytes,
                    DownloadBytes = kv.Value.DownloadBytes,
                    LastSeenUtc = kv.Value.LastSeenUtc
                };
            }
        }
    }

    /// <summary>
    /// 将近 45 秒上下行速率按时间顺序复制到调用方缓冲区（零堆分配）。
    /// </summary>
    public void CopySpeedHistory(long[] upDest, long[] downDest)
    {
        lock (_sync)
        {
            int count = Math.Min(SparklineCapacity, Math.Min(upDest.Length, downDest.Length));
            for (int i = 0; i < count; i++)
            {
                int idx = (_ringHead + i) % SparklineCapacity;
                upDest[i] = _upSpeedRing[idx];
                downDest[i] = _downSpeedRing[idx];
            }
        }
    }

    /// <summary>
    /// ETW 热路径单次记录入口。
    /// </summary>
    public void RecordBytes(int pid, bool isUpload, long bytes)
    {
        if (bytes <= 0)
            return;

        if (isUpload)
            RecordBatch(pid, bytes, 0);
        else
            RecordBatch(pid, 0, bytes);
    }

    /// <summary>
    /// ETW 批量记录入口：TryGetValue 快速路径 + 纯原子累计，不加锁。
    /// </summary>
    public void RecordBatch(int pid, long uploadBytes, long downloadBytes)
    {
        if (uploadBytes <= 0 && downloadBytes <= 0)
            return;

        if (!_pidCounters.TryGetValue(pid, out var counter))
        {
            counter = _pidCounters.GetOrAdd(pid, PidCounterFactory);
        }

        if (uploadBytes > 0)
            Interlocked.Add(ref counter.PendingUpload, uploadBytes);
        if (downloadBytes > 0)
            Interlocked.Add(ref counter.PendingDownload, downloadBytes);
    }

    /// <summary>
    /// 每秒在后台定时触发一次：先在锁外消费待结算字节并解析进程信息，再进入短锁完成内存聚合与告警检测。
    /// 当主窗口隐藏或最小化时，传入 includeItemList=false 可跳过列表对象构造与空闲进程查询。
    /// </summary>
    public LiveTrafficSnapshot Tick(AppSettings settings, bool includeItemList = true)
    {
        DateTime nowUtc = DateTime.UtcNow;
        double elapsedSeconds = Math.Max(0.25, Math.Min(5.0, (nowUtc - _lastTickUtc).TotalSeconds));
        _lastTickUtc = nowUtc;

        // 阶段 1（锁外）：提取所有 PID 原子增量，并仅对有流量变化或首次出现的进程执行低开销 Win32 解析
        _tickSamples.Clear();
        foreach (var kv in _pidCounters)
        {
            int pid = kv.Key;
            PidCounter counter = kv.Value;

            long deltaUp = Interlocked.Exchange(ref counter.PendingUpload, 0);
            long deltaDown = Interlocked.Exchange(ref counter.PendingDownload, 0);
            bool hasDelta = deltaUp > 0 || deltaDown > 0;

            if (!hasDelta && !includeItemList)
            {
                // 后台静默模式且无新流量：只归零速率，跳过任何解析与分配
                counter.LastUploadSpeed = 0;
                counter.LastDownloadSpeed = 0;
                continue;
            }

            ProcessMetadata? resolvedMeta = null;
            if (hasDelta || counter.CachedMeta == null)
            {
                resolvedMeta = _processCache.Resolve(pid);
            }

            _tickSamples.Add(new TickSample(pid, counter, deltaUp, deltaDown, resolvedMeta));
        }

        DailyTrafficFile? rolledFile = null;
        string? rolledDate = null;
        List<TrafficAlertEvent>? alertsToEmit = null;
        LiveTrafficSnapshot snapshot;
        bool needCleanup = false;

        // 阶段 2（短锁纯内存聚合）：不执行任何 Win32 / 磁盘 I/O
        lock (_sync)
        {
            DateTime localToday = DateTime.Today;
            if (localToday != _currentLocalDate)
            {
                rolledDate = _currentDate;
                rolledFile = BuildDailyFileUnlocked(_currentDate);
                _currentLocalDate = localToday;
                _currentDate = localToday.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                _todayApps.Clear();
                _alertTrackers.Clear();
                foreach (var c in _pidCounters.Values)
                {
                    c.SessionUpload = 0;
                    c.SessionDownload = 0;
                }
                _isDirty = false;
            }

            _ticksUntilCleanup--;
            if (_ticksUntilCleanup <= 0)
            {
                _ticksUntilCleanup = 60;
                needCleanup = _pidCounters.Count > 0;
                if (needCleanup)
                    _activePidSet.Clear();
            }

            long totalUpSpeed = 0;
            long totalDownSpeed = 0;
            long todayTotalUp = 0;
            long todayTotalDown = 0;
            int activeCount = 0;

            _appSpeedMap.Clear();
            List<TrafficDisplayItem>? perPidItems = includeItemList && !settings.MergeSameAppProcesses
                ? new List<TrafficDisplayItem>(_tickSamples.Count + 8)
                : null;

            for (int i = 0; i < _tickSamples.Count; i++)
            {
                TickSample sample = _tickSamples[i];
                int pid = sample.Pid;
                PidCounter counter = sample.Counter;
                long deltaUp = sample.DeltaUp;
                long deltaDown = sample.DeltaDown;
                bool hasDelta = deltaUp > 0 || deltaDown > 0;

                if (hasDelta)
                {
                    counter.SessionUpload += deltaUp;
                    counter.SessionDownload += deltaDown;
                    counter.LastActiveUtc = nowUtc;
                    activeCount++;
                    _isDirty = true;
                    if (needCleanup)
                        _activePidSet.Add(pid);
                }

                bool hasSessionTraffic = counter.SessionUpload > 0 || counter.SessionDownload > 0;
                if (!hasSessionTraffic && !hasDelta)
                {
                    counter.LastUploadSpeed = 0;
                    counter.LastDownloadSpeed = 0;
                    continue;
                }

                ProcessMetadata meta = sample.ResolvedMeta ?? counter.CachedMeta!;
                counter.CachedMeta = meta;

                long upBps = hasDelta ? (long)Math.Round(deltaUp / elapsedSeconds) : 0;
                long downBps = hasDelta ? (long)Math.Round(deltaDown / elapsedSeconds) : 0;
                counter.LastUploadSpeed = upBps;
                counter.LastDownloadSpeed = downBps;

                if (!_todayApps.TryGetValue(meta.AppKey, out var dailyEntry))
                {
                    dailyEntry = new DailyAppEntry
                    {
                        AppKey = meta.AppKey,
                        ProcessName = meta.ProcessName,
                        DisplayName = meta.DisplayName,
                        ExecutablePath = meta.ExecutablePath,
                        LastSeenUtc = nowUtc
                    };
                    _todayApps[meta.AppKey] = dailyEntry;
                }
                else
                {
                    if (string.IsNullOrEmpty(dailyEntry.ExecutablePath) && !string.IsNullOrEmpty(meta.ExecutablePath))
                        dailyEntry.ExecutablePath = meta.ExecutablePath;
                    // 当后台异步解析出真实 FileDescription 时，自动更新原有占位进程名
                    if (!string.IsNullOrEmpty(meta.DisplayName) &&
                        (string.IsNullOrEmpty(dailyEntry.DisplayName) ||
                         (string.Equals(dailyEntry.DisplayName, dailyEntry.ProcessName, StringComparison.OrdinalIgnoreCase) &&
                          !string.Equals(meta.DisplayName, dailyEntry.DisplayName, StringComparison.Ordinal))))
                    {
                        dailyEntry.DisplayName = meta.DisplayName;
                    }
                }

                if (hasDelta)
                {
                    dailyEntry.UploadBytes += deltaUp;
                    dailyEntry.DownloadBytes += deltaDown;
                    dailyEntry.LastSeenUtc = nowUtc;

                    totalUpSpeed += upBps;
                    totalDownSpeed += downBps;

                    if (_appSpeedMap.TryGetValue(meta.AppKey, out var agg))
                    {
                        _appSpeedMap[meta.AppKey] = (agg.UpBps + upBps, agg.DownBps + downBps, agg.ActivePids + 1);
                    }
                    else
                    {
                        _appSpeedMap[meta.AppKey] = (upBps, downBps, 1);
                    }
                }

                if (perPidItems != null)
                {
                    perPidItems.Add(new TrafficDisplayItem
                    {
                        RowKey = counter.RowKey,
                        AppKey = meta.AppKey,
                        Pid = pid,
                        PidLabel = counter.PidLabel,
                        ProcessName = meta.ProcessName,
                        DisplayName = meta.DisplayName,
                        ExecutablePath = meta.ExecutablePath,
                        UploadSpeedBps = upBps,
                        DownloadSpeedBps = downBps,
                        PeriodUploadBytes = counter.SessionUpload,
                        PeriodDownloadBytes = counter.SessionDownload
                    });
                }
            }

            // 写入近 45 秒固定环形波形缓冲（零分配）
            _upSpeedRing[_ringHead] = totalUpSpeed;
            _downSpeedRing[_ringHead] = totalDownSpeed;
            _ringHead = (_ringHead + 1) % SparklineCapacity;

            List<TrafficDisplayItem>? mergedItems = includeItemList && settings.MergeSameAppProcesses
                ? new List<TrafficDisplayItem>(_todayApps.Count)
                : null;

            if (perPidItems != null)
            {
                PopulateSessionTotalsByApp(perPidItems, _sessionTotalsByApp);
            }

            bool checkAlerts = settings.EnableAlerts;

            foreach (var daily in _todayApps.Values)
            {
                todayTotalUp += daily.UploadBytes;
                todayTotalDown += daily.DownloadBytes;

                _appSpeedMap.TryGetValue(daily.AppKey, out var live);

                if (checkAlerts)
                {
                    EvaluateAlertsUnlocked(daily, live.UpBps, live.DownBps, settings, nowUtc, ref alertsToEmit);
                }

                if (mergedItems != null)
                {
                    mergedItems.Add(new TrafficDisplayItem
                    {
                        RowKey = "app:" + daily.AppKey,
                        AppKey = daily.AppKey,
                        Pid = null,
                        PidLabel = live.ActivePids > 0 ? $"{live.ActivePids} 进程" : "已退出",
                        ProcessName = daily.ProcessName,
                        DisplayName = daily.DisplayName,
                        ExecutablePath = daily.ExecutablePath,
                        UploadSpeedBps = live.UpBps,
                        DownloadSpeedBps = live.DownBps,
                        PeriodUploadBytes = daily.UploadBytes,
                        PeriodDownloadBytes = daily.DownloadBytes
                    });
                }
                else if (perPidItems != null)
                {
                    // 补齐同软件今日更早的历史累计（重启前或已退出子进程），确保列表总和与顶部今日累计 100% 一致
                    bool hasActivePid = _sessionTotalsByApp.TryGetValue(daily.AppKey, out var sessionSum);
                    long residualUp = Math.Max(0, daily.UploadBytes - sessionSum.Up);
                    long residualDown = Math.Max(0, daily.DownloadBytes - sessionSum.Down);
                    if (residualUp > 0 || residualDown > 0)
                    {
                        perPidItems.Add(new TrafficDisplayItem
                        {
                            RowKey = (hasActivePid ? "earlier:" : "exited:") + daily.AppKey,
                            AppKey = daily.AppKey,
                            Pid = null,
                            PidLabel = hasActivePid ? "更早累计" : "已退出",
                            ProcessName = daily.ProcessName,
                            DisplayName = daily.DisplayName,
                            ExecutablePath = daily.ExecutablePath,
                            UploadSpeedBps = 0,
                            DownloadSpeedBps = 0,
                            PeriodUploadBytes = residualUp,
                            PeriodDownloadBytes = residualDown
                        });
                    }
                }
            }

            IReadOnlyList<TrafficDisplayItem> finalItems = !includeItemList
                ? Array.Empty<TrafficDisplayItem>()
                : (mergedItems ?? perPidItems ?? (IReadOnlyList<TrafficDisplayItem>)Array.Empty<TrafficDisplayItem>());

            snapshot = new LiveTrafficSnapshot
            {
                CurrentDate = _currentDate,
                TotalUploadSpeedBps = totalUpSpeed,
                TotalDownloadSpeedBps = totalDownSpeed,
                TodayTotalUploadBytes = todayTotalUp,
                TodayTotalDownloadBytes = todayTotalDown,
                ActiveProcessCount = activeCount,
                Items = finalItems
            };
        }

        // 阶段 3（锁外）：清理长期无活跃进程缓存、派发跨日保存与告警通知
        if (needCleanup)
        {
            CleanupOldPidCounters(nowUtc, _activePidSet);
        }

        if (rolledFile != null && rolledDate != null)
        {
            var rDate = rolledDate;
            var rFile = rolledFile;
            Task.Run(() => DayRolledOver?.Invoke(rDate, rFile));
        }

        if (alertsToEmit is { Count: > 0 })
        {
            var batch = alertsToEmit;
            Task.Run(() =>
            {
                foreach (var alert in batch)
                    AlertTriggered?.Invoke(alert);
            });
        }

        return snapshot;
    }

    private void EvaluateAlertsUnlocked(
        DailyAppEntry entry,
        long upBps,
        long downBps,
        AppSettings settings,
        DateTime nowUtc,
        ref List<TrafficAlertEvent>? alerts)
    {
        bool hasSpeed = upBps > 0 || downBps > 0;
        long dailyThresholdBytes = settings.DailyTotalAlertGB > 0
            ? (long)(settings.DailyTotalAlertGB * 1024 * 1024 * 1024)
            : 0;
        bool exceedsDaily = dailyThresholdBytes > 0 && entry.TotalBytes >= dailyThresholdBytes;

        // 既无实时流量又未达日累计阈值且没有追踪器时，直接跳过避免无谓分配 AlertTracker
        if (!hasSpeed && !exceedsDaily && !_alertTrackers.ContainsKey(entry.AppKey))
            return;

        if (!_alertTrackers.TryGetValue(entry.AppKey, out var tracker))
        {
            tracker = new AlertTracker();
            _alertTrackers[entry.AppKey] = tracker;
        }

        int sustain = Math.Max(1, settings.SpeedAlertSustainedSeconds);
        TimeSpan cooldown = TimeSpan.FromMinutes(Math.Max(1, settings.AlertCooldownMinutes));

        // 1. 持续高上行网速检测
        if (settings.UploadSpeedAlertMBps > 0)
        {
            long thresholdBps = (long)(settings.UploadSpeedAlertMBps * 1024 * 1024);
            if (upBps >= thresholdBps)
            {
                tracker.SustainedUploadSeconds++;
                if (tracker.SustainedUploadSeconds >= sustain && (nowUtc - tracker.LastSpeedAlertUtc) >= cooldown)
                {
                    tracker.LastSpeedAlertUtc = nowUtc;
                    tracker.SustainedUploadSeconds = 0;
                    alerts ??= new List<TrafficAlertEvent>(2);
                    alerts.Add(new TrafficAlertEvent(
                        nowUtc,
                        "UploadSpeed",
                        "高上行流量提醒",
                        $"{entry.DisplayName} 当前上行达 {Services.ByteFormatter.FormatSpeed(upBps)}（阈值 {settings.UploadSpeedAlertMBps:0.##} MB/s）",
                        entry.DisplayName,
                        entry.ProcessName,
                        entry.ExecutablePath,
                        true));
                }
            }
            else
            {
                tracker.SustainedUploadSeconds = 0;
            }
        }

        // 2. 持续高下行网速检测
        if (settings.DownloadSpeedAlertMBps > 0)
        {
            long thresholdBps = (long)(settings.DownloadSpeedAlertMBps * 1024 * 1024);
            if (downBps >= thresholdBps)
            {
                tracker.SustainedDownloadSeconds++;
                if (tracker.SustainedDownloadSeconds >= sustain && (nowUtc - tracker.LastSpeedAlertUtc) >= cooldown)
                {
                    tracker.LastSpeedAlertUtc = nowUtc;
                    tracker.SustainedDownloadSeconds = 0;
                    alerts ??= new List<TrafficAlertEvent>(2);
                    alerts.Add(new TrafficAlertEvent(
                        nowUtc,
                        "DownloadSpeed",
                        "高下行流量提醒",
                        $"{entry.DisplayName} 当前下行达 {Services.ByteFormatter.FormatSpeed(downBps)}（阈值 {settings.DownloadSpeedAlertMBps:0.##} MB/s）",
                        entry.DisplayName,
                        entry.ProcessName,
                        entry.ExecutablePath,
                        false));
                }
            }
            else
            {
                tracker.SustainedDownloadSeconds = 0;
            }
        }

        // 3. 单软件今日大流量累计提醒（每日仅触发一次）
        if (exceedsDaily && !tracker.DailyTotalAlerted)
        {
            tracker.DailyTotalAlerted = true;
            alerts ??= new List<TrafficAlertEvent>(2);
            alerts.Add(new TrafficAlertEvent(
                nowUtc,
                "DailyTotal",
                "单日累计大流量提醒",
                $"{entry.DisplayName} 今日累计流量已达 {Services.ByteFormatter.FormatBytes(entry.TotalBytes)}（↑{Services.ByteFormatter.FormatBytes(entry.UploadBytes)} / ↓{Services.ByteFormatter.FormatBytes(entry.DownloadBytes)}）",
                entry.DisplayName,
                entry.ProcessName,
                entry.ExecutablePath,
                true));
        }
    }

    private void CleanupOldPidCounters(DateTime nowUtc, HashSet<int> activePidSet)
    {
        DateTime expire = nowUtc.AddMinutes(-30);
        foreach (var kv in _pidCounters)
        {
            if (!activePidSet.Contains(kv.Key) && kv.Value.LastActiveUtc < expire)
            {
                _pidCounters.TryRemove(kv.Key, out _);
            }
        }

        _processCache.PruneStaleEntries(activePidSet);
    }

    /// <summary>
    /// 只读构建一份当前界面快照（不消费待结算字节，也不扰动 1 秒速率波形周期），供展开窗口或切换合并模式时瞬时刷新。
    /// </summary>
    public LiveTrafficSnapshot GetDisplaySnapshot(AppSettings settings)
    {
        // 先在锁外确保缺少 CachedMeta 的进程完成解析
        foreach (var kv in _pidCounters)
        {
            var counter = kv.Value;
            if (counter.CachedMeta == null &&
                (counter.SessionUpload > 0 || counter.SessionDownload > 0 || counter.LastUploadSpeed > 0 || counter.LastDownloadSpeed > 0))
            {
                counter.CachedMeta = _processCache.Resolve(kv.Key);
            }
        }

        lock (_sync)
        {
            long totalUpSpeed = 0;
            long totalDownSpeed = 0;
            long todayTotalUp = 0;
            long todayTotalDown = 0;
            int activeCount = 0;

            var appSpeedMap = new Dictionary<string, (long UpBps, long DownBps, int ActivePids)>(StringComparer.OrdinalIgnoreCase);
            var perPidItems = settings.MergeSameAppProcesses ? null : new List<TrafficDisplayItem>();

            foreach (var kv in _pidCounters)
            {
                int pid = kv.Key;
                PidCounter counter = kv.Value;
                long upBps = counter.LastUploadSpeed;
                long downBps = counter.LastDownloadSpeed;
                bool isActive = upBps > 0 || downBps > 0;

                if (counter.SessionUpload == 0 && counter.SessionDownload == 0 && !isActive)
                    continue;

                ProcessMetadata? meta = counter.CachedMeta;
                if (meta == null)
                    continue;

                if (isActive)
                {
                    activeCount++;
                    totalUpSpeed += upBps;
                    totalDownSpeed += downBps;

                    if (appSpeedMap.TryGetValue(meta.AppKey, out var agg))
                        appSpeedMap[meta.AppKey] = (agg.UpBps + upBps, agg.DownBps + downBps, agg.ActivePids + 1);
                    else
                        appSpeedMap[meta.AppKey] = (upBps, downBps, 1);
                }

                perPidItems?.Add(new TrafficDisplayItem
                {
                    RowKey = counter.RowKey,
                    AppKey = meta.AppKey,
                    Pid = pid,
                    PidLabel = counter.PidLabel,
                    ProcessName = meta.ProcessName,
                    DisplayName = meta.DisplayName,
                    ExecutablePath = meta.ExecutablePath,
                    UploadSpeedBps = upBps,
                    DownloadSpeedBps = downBps,
                    PeriodUploadBytes = counter.SessionUpload,
                    PeriodDownloadBytes = counter.SessionDownload
                });
            }

            var mergedItems = settings.MergeSameAppProcesses ? new List<TrafficDisplayItem>(_todayApps.Count) : null;
            Dictionary<string, (long Up, long Down)>? sessionTotals = null;
            if (perPidItems != null)
            {
                sessionTotals = new Dictionary<string, (long Up, long Down)>(StringComparer.OrdinalIgnoreCase);
                PopulateSessionTotalsByApp(perPidItems, sessionTotals);
            }

            foreach (var daily in _todayApps.Values)
            {
                todayTotalUp += daily.UploadBytes;
                todayTotalDown += daily.DownloadBytes;
                appSpeedMap.TryGetValue(daily.AppKey, out var live);

                if (mergedItems != null)
                {
                    mergedItems.Add(new TrafficDisplayItem
                    {
                        RowKey = "app:" + daily.AppKey,
                        AppKey = daily.AppKey,
                        Pid = null,
                        PidLabel = live.ActivePids > 0 ? $"{live.ActivePids} 进程" : "已退出",
                        ProcessName = daily.ProcessName,
                        DisplayName = daily.DisplayName,
                        ExecutablePath = daily.ExecutablePath,
                        UploadSpeedBps = live.UpBps,
                        DownloadSpeedBps = live.DownBps,
                        PeriodUploadBytes = daily.UploadBytes,
                        PeriodDownloadBytes = daily.DownloadBytes
                    });
                }
                else if (perPidItems != null && sessionTotals != null)
                {
                    bool hasActivePid = sessionTotals.TryGetValue(daily.AppKey, out var sessionSum);
                    long residualUp = Math.Max(0, daily.UploadBytes - sessionSum.Up);
                    long residualDown = Math.Max(0, daily.DownloadBytes - sessionSum.Down);
                    if (residualUp > 0 || residualDown > 0)
                    {
                        perPidItems.Add(new TrafficDisplayItem
                        {
                            RowKey = (hasActivePid ? "earlier:" : "exited:") + daily.AppKey,
                            AppKey = daily.AppKey,
                            Pid = null,
                            PidLabel = hasActivePid ? "更早累计" : "已退出",
                            ProcessName = daily.ProcessName,
                            DisplayName = daily.DisplayName,
                            ExecutablePath = daily.ExecutablePath,
                            UploadSpeedBps = 0,
                            DownloadSpeedBps = 0,
                            PeriodUploadBytes = residualUp,
                            PeriodDownloadBytes = residualDown
                        });
                    }
                }
            }

            return new LiveTrafficSnapshot
            {
                CurrentDate = _currentDate,
                TotalUploadSpeedBps = totalUpSpeed,
                TotalDownloadSpeedBps = totalDownSpeed,
                TodayTotalUploadBytes = todayTotalUp,
                TodayTotalDownloadBytes = todayTotalDown,
                ActiveProcessCount = activeCount,
                Items = mergedItems ?? perPidItems ?? (IReadOnlyList<TrafficDisplayItem>)Array.Empty<TrafficDisplayItem>()
            };
        }
    }

    /// <summary>
    /// 只读导出当前当日汇总快照（不清除脏标记，供多日区间汇总实时合并今日数据）。
    /// </summary>
    public DailyTrafficFile CreateTodaySnapshotReadOnly()
    {
        lock (_sync)
        {
            return BuildDailyFileUnlocked(_currentDate);
        }
    }

    /// <summary>
    /// 导出当前当日汇总用于持久化落盘，并清除脏标记。
    /// </summary>
    public DailyTrafficFile CreateTodaySnapshotForSave()
    {
        lock (_sync)
        {
            _isDirty = false;
            return BuildDailyFileUnlocked(_currentDate);
        }
    }

    private static void PopulateSessionTotalsByApp(
        List<TrafficDisplayItem> perPidItems,
        Dictionary<string, (long Up, long Down)> totals)
    {
        totals.Clear();
        for (int i = 0; i < perPidItems.Count; i++)
        {
            var item = perPidItems[i];
            if (totals.TryGetValue(item.AppKey, out var cur))
                totals[item.AppKey] = (cur.Up + item.PeriodUploadBytes, cur.Down + item.PeriodDownloadBytes);
            else
                totals[item.AppKey] = (item.PeriodUploadBytes, item.PeriodDownloadBytes);
        }
    }

    private DailyTrafficFile BuildDailyFileUnlocked(string date)
    {
        var file = new DailyTrafficFile
        {
            Date = date,
            UpdatedAtUtc = DateTime.UtcNow,
            Apps = new Dictionary<string, DailyAppEntry>(_todayApps.Count, StringComparer.OrdinalIgnoreCase)
        };

        foreach (var kv in _todayApps)
        {
            if (kv.Value.TotalBytes <= 0)
                continue;

            file.Apps[kv.Key] = new DailyAppEntry
            {
                AppKey = kv.Value.AppKey,
                ProcessName = kv.Value.ProcessName,
                DisplayName = kv.Value.DisplayName,
                ExecutablePath = kv.Value.ExecutablePath,
                UploadBytes = kv.Value.UploadBytes,
                DownloadBytes = kv.Value.DownloadBytes,
                LastSeenUtc = kv.Value.LastSeenUtc
            };
        }

        return file;
    }
}
