using System.Collections.Concurrent;
using NetFlowLite.Models;

namespace NetFlowLite.Core;

public sealed record TrafficAlertEvent(string Title, string Message, bool IsWarning);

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
/// 线程安全的实时流量聚合器：负责原子累计、每秒速率结算、按日累计汇总、跨日切换与异常告警检测。
/// </summary>
public sealed class TrafficAggregator
{
    private sealed class PidCounter
    {
        public long PendingUpload;
        public long PendingDownload;
        public long SessionUpload;
        public long SessionDownload;
        public long LastUploadSpeed;
        public long LastDownloadSpeed;
        public DateTime LastActiveUtc;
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
    private readonly object _sync = new();

    private string _currentDate;
    private DateTime _lastTickUtc = DateTime.UtcNow;

    public event Action<TrafficAlertEvent>? AlertTriggered;
    public event Action<string, DailyTrafficFile>? DayRolledOver;

    public TrafficAggregator(ProcessInfoCache processCache)
    {
        _processCache = processCache;
        _currentDate = DateTime.Now.ToString("yyyy-MM-dd");
    }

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
    /// ETW 热路径调用：纯原子计数，极低延迟，不加锁。
    /// </summary>
    public void RecordBytes(int pid, bool isUpload, long bytes)
    {
        if (bytes <= 0)
            return;

        var counter = _pidCounters.GetOrAdd(pid, _ => new PidCounter());
        if (isUpload)
            Interlocked.Add(ref counter.PendingUpload, bytes);
        else
            Interlocked.Add(ref counter.PendingDownload, bytes);
    }

    /// <summary>
    /// 每秒触发一次：计算实时速率、合并今日累计、执行异常流量告警并输出界面快照。
    /// </summary>
    public LiveTrafficSnapshot Tick(AppSettings settings)
    {
        DateTime nowUtc = DateTime.UtcNow;
        double elapsedSeconds = Math.Max(0.25, Math.Min(5.0, (nowUtc - _lastTickUtc).TotalSeconds));
        _lastTickUtc = nowUtc;

        string todayDate = DateTime.Now.ToString("yyyy-MM-dd");
        DailyTrafficFile? rolledFile = null;
        string? rolledDate = null;

        long totalUpSpeed = 0;
        long totalDownSpeed = 0;
        long todayTotalUp = 0;
        long todayTotalDown = 0;
        int activeCount = 0;

        var appSpeedMap = new Dictionary<string, (long UpBps, long DownBps, int ActivePids, DailyAppEntry Entry)>(
            StringComparer.OrdinalIgnoreCase);
        var perPidItems = new List<TrafficDisplayItem>();
        var activePidSet = new HashSet<int>();
        var alertsToEmit = new List<TrafficAlertEvent>();

        lock (_sync)
        {
            // 检测跨午夜：先保存昨天数据，再清空今日累计
            if (!string.Equals(_currentDate, todayDate, StringComparison.Ordinal))
            {
                rolledDate = _currentDate;
                rolledFile = BuildDailyFileUnlocked(_currentDate);
                _currentDate = todayDate;
                _todayApps.Clear();
                _alertTrackers.Clear();
            }

            foreach (var kv in _pidCounters)
            {
                int pid = kv.Key;
                PidCounter counter = kv.Value;

                long deltaUp = Interlocked.Exchange(ref counter.PendingUpload, 0);
                long deltaDown = Interlocked.Exchange(ref counter.PendingDownload, 0);

                long upBps = (long)Math.Round(deltaUp / elapsedSeconds);
                long downBps = (long)Math.Round(deltaDown / elapsedSeconds);

                counter.LastUploadSpeed = upBps;
                counter.LastDownloadSpeed = downBps;

                if (deltaUp > 0 || deltaDown > 0)
                {
                    counter.SessionUpload += deltaUp;
                    counter.SessionDownload += deltaDown;
                    counter.LastActiveUtc = nowUtc;
                    activeCount++;
                    activePidSet.Add(pid);
                }

                // 若长时间无流量且已不在本次会话产生数据，可忽略
                bool hasSessionTraffic = counter.SessionUpload > 0 || counter.SessionDownload > 0;
                if (!hasSessionTraffic && upBps == 0 && downBps == 0)
                    continue;

                var meta = _processCache.Resolve(pid);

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
                    if (string.IsNullOrEmpty(dailyEntry.DisplayName) && !string.IsNullOrEmpty(meta.DisplayName))
                        dailyEntry.DisplayName = meta.DisplayName;
                }

                if (deltaUp > 0 || deltaDown > 0)
                {
                    dailyEntry.UploadBytes += deltaUp;
                    dailyEntry.DownloadBytes += deltaDown;
                    dailyEntry.LastSeenUtc = nowUtc;
                }

                totalUpSpeed += upBps;
                totalDownSpeed += downBps;

                if (appSpeedMap.TryGetValue(meta.AppKey, out var agg))
                {
                    appSpeedMap[meta.AppKey] = (
                        agg.UpBps + upBps,
                        agg.DownBps + downBps,
                        agg.ActivePids + (upBps > 0 || downBps > 0 ? 1 : 0),
                        dailyEntry);
                }
                else
                {
                    appSpeedMap[meta.AppKey] = (upBps, downBps, upBps > 0 || downBps > 0 ? 1 : 0, dailyEntry);
                }

                if (!settings.MergeSameAppProcesses)
                {
                    perPidItems.Add(new TrafficDisplayItem
                    {
                        RowKey = $"pid:{pid}",
                        AppKey = meta.AppKey,
                        Pid = pid,
                        PidLabel = pid.ToString(),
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

            // 汇总今日全局总流量并补充今日曾有流量但进程已关闭的软件
            var mergedItems = new List<TrafficDisplayItem>();
            var activeAppKeysInPidMode = new HashSet<string>(perPidItems.Select(x => x.AppKey), StringComparer.OrdinalIgnoreCase);

            foreach (var daily in _todayApps.Values)
            {
                todayTotalUp += daily.UploadBytes;
                todayTotalDown += daily.DownloadBytes;

                appSpeedMap.TryGetValue(daily.AppKey, out var live);

                // 告警检测按软件维度执行（防止单个浏览器多进程重复轰炸通知）
                EvaluateAlertsUnlocked(daily, live.UpBps, live.DownBps, settings, nowUtc, alertsToEmit);

                if (settings.MergeSameAppProcesses)
                {
                    mergedItems.Add(new TrafficDisplayItem
                    {
                        RowKey = $"app:{daily.AppKey}",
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
                else if (!activeAppKeysInPidMode.Contains(daily.AppKey) && daily.TotalBytes > 0)
                {
                    // 今日运行过但当前已退出的软件，仍保留在今日账单中
                    perPidItems.Add(new TrafficDisplayItem
                    {
                        RowKey = $"exited:{daily.AppKey}",
                        AppKey = daily.AppKey,
                        Pid = null,
                        PidLabel = "已退出",
                        ProcessName = daily.ProcessName,
                        DisplayName = daily.DisplayName,
                        ExecutablePath = daily.ExecutablePath,
                        UploadSpeedBps = 0,
                        DownloadSpeedBps = 0,
                        PeriodUploadBytes = daily.UploadBytes,
                        PeriodDownloadBytes = daily.DownloadBytes
                    });
                }
            }

            // 定期清理长时间无活动且已退出进程的 PID 计数
            CleanupOldPidCounters(nowUtc, activePidSet);

            var finalItems = settings.MergeSameAppProcesses ? mergedItems : perPidItems;

            var snapshot = new LiveTrafficSnapshot
            {
                CurrentDate = _currentDate,
                TotalUploadSpeedBps = totalUpSpeed,
                TotalDownloadSpeedBps = totalDownSpeed,
                TodayTotalUploadBytes = todayTotalUp,
                TodayTotalDownloadBytes = todayTotalDown,
                ActiveProcessCount = activeCount,
                Items = finalItems
            };

            // 锁外派发事件
            if (rolledFile != null && rolledDate != null)
            {
                Task.Run(() => DayRolledOver?.Invoke(rolledDate, rolledFile));
            }

            if (alertsToEmit.Count > 0)
            {
                Task.Run(() =>
                {
                    foreach (var alert in alertsToEmit)
                        AlertTriggered?.Invoke(alert);
                });
            }

            return snapshot;
        }
    }

    private void EvaluateAlertsUnlocked(
        DailyAppEntry entry,
        long upBps,
        long downBps,
        AppSettings settings,
        DateTime nowUtc,
        List<TrafficAlertEvent> alerts)
    {
        if (!settings.EnableAlerts)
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
                    alerts.Add(new TrafficAlertEvent(
                        "高上行流量提醒",
                        $"{entry.DisplayName} 当前上行达 {Services.ByteFormatter.FormatSpeed(upBps)}（阈值 {settings.UploadSpeedAlertMBps:0.##} MB/s）",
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
                    alerts.Add(new TrafficAlertEvent(
                        "高下行流量提醒",
                        $"{entry.DisplayName} 当前下行达 {Services.ByteFormatter.FormatSpeed(downBps)}（阈值 {settings.DownloadSpeedAlertMBps:0.##} MB/s）",
                        false));
                }
            }
            else
            {
                tracker.SustainedDownloadSeconds = 0;
            }
        }

        // 3. 单软件今日大流量累计提醒（每日仅触发一次）
        if (settings.DailyTotalAlertGB > 0 && !tracker.DailyTotalAlerted)
        {
            long thresholdBytes = (long)(settings.DailyTotalAlertGB * 1024 * 1024 * 1024);
            if (entry.TotalBytes >= thresholdBytes)
            {
                tracker.DailyTotalAlerted = true;
                alerts.Add(new TrafficAlertEvent(
                    "单日累计大流量提醒",
                    $"{entry.DisplayName} 今日累计流量已达 {Services.ByteFormatter.FormatBytes(entry.TotalBytes)}（↑{Services.ByteFormatter.FormatBytes(entry.UploadBytes)} / ↓{Services.ByteFormatter.FormatBytes(entry.DownloadBytes)}）",
                    true));
            }
        }
    }

    private void CleanupOldPidCounters(DateTime nowUtc, HashSet<int> activePidSet)
    {
        if (_pidCounters.Count <= 200)
            return;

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
    /// 导出当前当日汇总用于持久化落盘。
    /// </summary>
    public DailyTrafficFile CreateTodaySnapshotForSave()
    {
        lock (_sync)
        {
            return BuildDailyFileUnlocked(_currentDate);
        }
    }

    /// <summary>
    /// 清空今日统计数据（用户点击“清空今日统计”时调用）。
    /// </summary>
    public void ResetToday()
    {
        lock (_sync)
        {
            _todayApps.Clear();
            _alertTrackers.Clear();
            _pidCounters.Clear();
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
