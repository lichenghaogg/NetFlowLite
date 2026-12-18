using System.Runtime.Serialization;

namespace NetFlowLite.Models;

/// <summary>
/// 软件流量统计持久化条目（按日、按软件路径/名称聚合）。
/// </summary>
[DataContract]
public sealed class DailyAppEntry
{
    [DataMember]
    public string AppKey { get; set; } = string.Empty;

    [DataMember]
    public string ProcessName { get; set; } = string.Empty;

    [DataMember]
    public string DisplayName { get; set; } = string.Empty;

    [DataMember]
    public string ExecutablePath { get; set; } = string.Empty;

    [DataMember]
    public long UploadBytes { get; set; }

    [DataMember]
    public long DownloadBytes { get; set; }

    [DataMember]
    public DateTime LastSeenUtc { get; set; }

    [IgnoreDataMember]
    public long TotalBytes => UploadBytes + DownloadBytes;

    [OnDeserializing]
    private void OnDeserializing(StreamingContext context)
    {
        AppKey = string.Empty;
        ProcessName = string.Empty;
        DisplayName = string.Empty;
        ExecutablePath = string.Empty;
    }
}

/// <summary>
/// 单日流量记录文件模型（YYYY-MM-DD.json）。
/// </summary>
[DataContract]
public sealed class DailyTrafficFile
{
    [DataMember]
    public string Date { get; set; } = string.Empty;

    [DataMember]
    public DateTime UpdatedAtUtc { get; set; }

    [DataMember]
    public Dictionary<string, DailyAppEntry> Apps { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    [OnDeserializing]
    private void OnDeserializing(StreamingContext context)
    {
        Date = string.Empty;
        Apps = new Dictionary<string, DailyAppEntry>(StringComparer.OrdinalIgnoreCase);
    }
}

/// <summary>
/// 应用用户偏好与告警阈值配置。
/// </summary>
[DataContract]
public sealed class AppSettings
{
    /// <summary>是否隐藏 0 流量/无活动条目。</summary>
    [DataMember]
    public bool HideZeroTraffic { get; set; } = true;

    /// <summary>是否按软件合并同名多进程（默认关闭，保留按 PID 明细）。</summary>
    [DataMember]
    public bool MergeSameAppProcesses { get; set; } = false;

    /// <summary>是否忽略本机回环流量（127.0.0.1 / ::1）。</summary>
    [DataMember]
    public bool IgnoreLoopback { get; set; } = true;

    /// <summary>是否启用高网速/大流量托盘气泡提醒。</summary>
    [DataMember]
    public bool EnableAlerts { get; set; } = true;

    /// <summary>单软件上行速率提醒阈值（MB/s，0 表示关闭）。</summary>
    [DataMember]
    public double UploadSpeedAlertMBps { get; set; } = 2.0;

    /// <summary>单软件下行速率提醒阈值（MB/s，0 表示关闭，默认关闭）。</summary>
    [DataMember]
    public double DownloadSpeedAlertMBps { get; set; } = 0.0;

    /// <summary>单软件今日累计流量提醒阈值（GB，0 表示关闭）。</summary>
    [DataMember]
    public double DailyTotalAlertGB { get; set; } = 2.0;

    /// <summary>网速超标需连续持续多少秒才触发提醒（避免瞬时毛刺误报）。</summary>
    [DataMember]
    public int SpeedAlertSustainedSeconds { get; set; } = 3;

    /// <summary>同一软件网速提醒冷却时间（分钟）。</summary>
    [DataMember]
    public int AlertCooldownMinutes { get; set; } = 5;

    [OnDeserializing]
    private void OnDeserializing(StreamingContext context)
    {
        HideZeroTraffic = true;
        MergeSameAppProcesses = false;
        IgnoreLoopback = true;
        EnableAlerts = true;
        UploadSpeedAlertMBps = 2.0;
        DownloadSpeedAlertMBps = 0.0;
        DailyTotalAlertGB = 2.0;
        SpeedAlertSustainedSeconds = 3;
        AlertCooldownMinutes = 5;
    }
}

/// <summary>
/// 单条异常流量告警历史记录。
/// </summary>
[DataContract]
public sealed class AlertRecord
{
    [DataMember]
    public DateTime TimestampUtc { get; set; }

    /// <summary>告警分类：UploadSpeed / DownloadSpeed / DailyTotal。</summary>
    [DataMember]
    public string Category { get; set; } = string.Empty;

    [DataMember]
    public string Title { get; set; } = string.Empty;

    [DataMember]
    public string Message { get; set; } = string.Empty;

    [DataMember]
    public string DisplayName { get; set; } = string.Empty;

    [DataMember]
    public string ProcessName { get; set; } = string.Empty;

    [DataMember]
    public string ExecutablePath { get; set; } = string.Empty;

    [DataMember]
    public bool IsWarning { get; set; }

    [OnDeserializing]
    private void OnDeserializing(StreamingContext context)
    {
        Category = string.Empty;
        Title = string.Empty;
        Message = string.Empty;
        DisplayName = string.Empty;
        ProcessName = string.Empty;
        ExecutablePath = string.Empty;
    }
}

/// <summary>
/// 告警历史持久化文件模型（alerts.json）。
/// </summary>
[DataContract]
public sealed class AlertHistoryFile
{
    [DataMember]
    public List<AlertRecord> Records { get; set; } = new();

    [OnDeserializing]
    private void OnDeserializing(StreamingContext context)
    {
        Records = new List<AlertRecord>();
    }
}
