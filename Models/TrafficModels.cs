using System.Text.Json.Serialization;

namespace NetFlowLite.Models;

/// <summary>
/// 软件流量统计持久化条目（按日、按软件路径/名称聚合）。
/// </summary>
public sealed class DailyAppEntry
{
    public string AppKey { get; set; } = string.Empty;
    public string ProcessName { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string ExecutablePath { get; set; } = string.Empty;
    public long UploadBytes { get; set; }
    public long DownloadBytes { get; set; }
    public DateTime LastSeenUtc { get; set; }

    [JsonIgnore]
    public long TotalBytes => UploadBytes + DownloadBytes;
}

/// <summary>
/// 单日流量记录文件模型（YYYY-MM-DD.json）。
/// </summary>
public sealed class DailyTrafficFile
{
    public string Date { get; set; } = string.Empty;
    public DateTime UpdatedAtUtc { get; set; }
    public Dictionary<string, DailyAppEntry> Apps { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// 应用用户偏好与告警阈值配置。
/// </summary>
public sealed class AppSettings
{
    /// <summary>是否隐藏 0 流量/无活动条目。</summary>
    public bool HideZeroTraffic { get; set; } = true;

    /// <summary>是否按软件合并同名多进程（默认关闭，保留按 PID 明细）。</summary>
    public bool MergeSameAppProcesses { get; set; } = false;

    /// <summary>是否忽略本机回环流量（127.0.0.1 / ::1）。</summary>
    public bool IgnoreLoopback { get; set; } = true;

    /// <summary>是否启用高网速/大流量托盘气泡提醒。</summary>
    public bool EnableAlerts { get; set; } = true;

    /// <summary>单软件上行速率提醒阈值（MB/s，0 表示关闭）。</summary>
    public double UploadSpeedAlertMBps { get; set; } = 2.0;

    /// <summary>单软件下行速率提醒阈值（MB/s，0 表示关闭）。</summary>
    public double DownloadSpeedAlertMBps { get; set; } = 10.0;

    /// <summary>单软件今日累计流量提醒阈值（GB，0 表示关闭）。</summary>
    public double DailyTotalAlertGB { get; set; } = 2.0;

    /// <summary>网速超标需连续持续多少秒才触发提醒（避免瞬时毛刺误报）。</summary>
    public int SpeedAlertSustainedSeconds { get; set; } = 3;

    /// <summary>同一软件网速提醒冷却时间（分钟）。</summary>
    public int AlertCooldownMinutes { get; set; } = 5;
}
