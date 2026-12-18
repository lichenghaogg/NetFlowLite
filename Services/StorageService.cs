using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;
using NetFlowLite.Core;
using NetFlowLite.Models;

namespace NetFlowLite.Services;

/// <summary>
/// 本地轻量 JSON 持久化与 CSV 导出服务（数据目录位于 %LocalAppData%\NetFlowLite）：
/// - 直接流式 JSON 读写，消除 UTF-8 <-> UTF-16 双倍编码拷贝；
/// - 写锁 + 唯一临时文件原子替换，避免定时落盘/跨日/退出并发冲突；
/// - 不可变历史日期内存缓存，大幅加速日历弹窗与近 7 天/30 天聚合。
/// </summary>
public sealed class StorageService
{
    private const uint MOVEFILE_REPLACE_EXISTING = 0x1;
    private const int MaxPastCacheDays = 64;
    private const int MaxAlertHistoryRecords = 200;

    private static readonly DataContractJsonSerializerSettings JsonSettings = new()
    {
        UseSimpleDictionaryFormat = true,
        DateTimeFormat = new DateTimeFormat("yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK", CultureInfo.InvariantCulture)
    };

    private static readonly DataContractJsonSerializer SettingsSerializer = new(typeof(AppSettings), JsonSettings);
    private static readonly DataContractJsonSerializer DailyFileSerializer = new(typeof(DailyTrafficFile), JsonSettings);
    private static readonly DataContractJsonSerializer AlertHistorySerializer = new(typeof(AlertHistoryFile), JsonSettings);

    private static readonly char[] CsvSpecialChars = { ',', '"', '\n', '\r' };

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool MoveFileExW(string existingFileName, string newFileName, uint flags);

    private readonly string _rootDir;
    private readonly string _dataDir;
    private readonly string _settingsPath;
    private readonly string _alertsPath;
    private readonly object _writeLock = new();

    // 仅缓存严格早于今日（已不可变）的日期文件与有效数据标记，避免重复读盘和反序列化
    private readonly ConcurrentDictionary<string, DailyTrafficFile?> _pastDailyCache = new(StringComparer.Ordinal);

    public string RootDirectory => _rootDir;
    public string DataDirectory => _dataDir;

    public StorageService(string? customRootDir = null)
    {
        _rootDir = string.IsNullOrWhiteSpace(customRootDir)
            ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "NetFlowLite")
            : customRootDir!;
        _dataDir = Path.Combine(_rootDir, "data");
        _settingsPath = Path.Combine(_rootDir, "settings.json");
        _alertsPath = Path.Combine(_rootDir, "alerts.json");

        Directory.CreateDirectory(_rootDir);
        Directory.CreateDirectory(_dataDir);
    }

    public void ClearPastCache()
    {
        _pastDailyCache.Clear();
    }

    public AppSettings LoadSettings()
    {
        try
        {
            if (File.Exists(_settingsPath))
            {
                var settings = DeserializeJsonFromFile<AppSettings>(_settingsPath, SettingsSerializer);
                if (settings != null)
                    return settings;
            }
        }
        catch
        {
            // 配置损坏时回退默认配置
        }

        return new AppSettings();
    }

    public void SaveSettings(AppSettings settings)
    {
        lock (_writeLock)
        {
            try
            {
                WriteJsonAtomic(_settingsPath, settings, SettingsSerializer);
            }
            catch
            {
                // 忽略瞬时文件占用
            }
        }
    }

    public List<AlertRecord> LoadAlertHistory()
    {
        lock (_writeLock)
        {
            return LoadAlertHistoryUnlocked();
        }
    }

    public void AppendAlertRecord(AlertRecord record)
    {
        lock (_writeLock)
        {
            try
            {
                var records = LoadAlertHistoryUnlocked();
                records.Insert(0, record);
                if (records.Count > MaxAlertHistoryRecords)
                {
                    records.RemoveRange(MaxAlertHistoryRecords, records.Count - MaxAlertHistoryRecords);
                }

                WriteJsonAtomic(_alertsPath, new AlertHistoryFile { Records = records }, AlertHistorySerializer);
            }
            catch
            {
                // 忽略瞬时文件占用
            }
        }
    }

    public void ClearAlertHistory()
    {
        lock (_writeLock)
        {
            try
            {
                WriteJsonAtomic(_alertsPath, new AlertHistoryFile(), AlertHistorySerializer);
            }
            catch
            {
                // 忽略瞬时文件占用
            }
        }
    }

    private List<AlertRecord> LoadAlertHistoryUnlocked()
    {
        try
        {
            if (File.Exists(_alertsPath))
            {
                var history = DeserializeJsonFromFile<AlertHistoryFile>(_alertsPath, AlertHistorySerializer);
                if (history?.Records != null)
                {
                    var cleaned = new List<AlertRecord>(history.Records.Count);
                    for (int i = 0; i < history.Records.Count; i++)
                    {
                        if (history.Records[i] != null)
                            cleaned.Add(history.Records[i]);
                    }
                    return cleaned;
                }
            }
        }
        catch
        {
            // 告警历史文件损坏时回退为空列表
        }

        return new List<AlertRecord>();
    }

    public DailyTrafficFile? LoadDaily(string date)
    {
        bool isPastDay = IsPastDate(date);
        if (isPastDay && _pastDailyCache.TryGetValue(date, out var cached))
        {
            return cached;
        }

        string path = GetDailyPath(date);
        DailyTrafficFile? loaded = ReadDailyFromDisk(path);

        if (isPastDay)
        {
            TrimPastCacheIfNeeded();
            _pastDailyCache[date] = loaded;
        }

        return loaded;
    }

    public void SaveDaily(DailyTrafficFile file)
    {
        if (string.IsNullOrWhiteSpace(file.Date))
            return;

        lock (_writeLock)
        {
            try
            {
                string path = GetDailyPath(file.Date);
                WriteJsonAtomic(path, file, DailyFileSerializer);

                // 若刚写入的是过去日期（如跨午夜归档昨日），同步刷新历史缓存确保一致性
                if (IsPastDate(file.Date))
                {
                    TrimPastCacheIfNeeded();
                    _pastDailyCache[file.Date] = file;
                }
                else
                {
                    _pastDailyCache.TryRemove(file.Date, out _);
                }
            }
            catch
            {
                // 避免因杀软短暂锁文件导致崩溃
            }
        }
    }

    /// <summary>
    /// 检测指定日期范围内（闭区间）哪些日期存在有效流量数据（至少有一条 TotalBytes > 0 的记录）。
    /// 优先通过单次目录枚举过滤不存在的日期，并对过去日期命中内存缓存，大幅降低磁盘 I/O。
    /// </summary>
    public HashSet<string> GetDatesWithData(DateTime startDate, DateTime endDate)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        DateTime cursor = startDate.Date;
        DateTime end = endDate.Date;

        // 单次目录扫描获取已有文件日期集合，避免对空日期反复触发文件系统检查
        HashSet<string>? existingFileDates = null;
        try
        {
            existingFileDates = new HashSet<string>(StringComparer.Ordinal);
            foreach (string filePath in Directory.EnumerateFiles(_dataDir, "????-??-??.json"))
            {
                string name = Path.GetFileNameWithoutExtension(filePath);
                if (name.Length == 10)
                    existingFileDates.Add(name);
            }
        }
        catch
        {
            existingFileDates = null;
        }

        while (cursor <= end)
        {
            string dateStr = cursor.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            if (existingFileDates == null || existingFileDates.Contains(dateStr))
            {
                var file = LoadDaily(dateStr);
                if (file != null && HasAnyTraffic(file))
                {
                    result.Add(dateStr);
                }
            }
            cursor = cursor.AddDays(1);
        }

        return result;
    }

    /// <summary>
    /// 按软件维度聚合指定日期范围（闭区间）的累计流量；若范围包含当日，则优先合并实时内存快照确保数据最新。
    /// </summary>
    public (List<DailyAppEntry> Entries, int DaysWithData) AggregateDateRange(
        DateTime startDate,
        DateTime endDate,
        DailyTrafficFile? liveTodaySnapshot)
    {
        var merged = new Dictionary<string, DailyAppEntry>(StringComparer.OrdinalIgnoreCase);
        int daysWithData = 0;

        DateTime cursor = startDate.Date;
        DateTime end = endDate.Date;

        while (cursor <= end)
        {
            string dateStr = cursor.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            DailyTrafficFile? file = liveTodaySnapshot != null &&
                                     string.Equals(dateStr, liveTodaySnapshot.Date, StringComparison.Ordinal)
                ? liveTodaySnapshot
                : LoadDaily(dateStr);

            if (file != null && file.Apps.Count > 0)
            {
                bool dayHasTraffic = false;
                foreach (var app in file.Apps.Values)
                {
                    if (app.TotalBytes <= 0)
                        continue;

                    dayHasTraffic = true;
                    if (!merged.TryGetValue(app.AppKey, out var agg))
                    {
                        merged[app.AppKey] = new DailyAppEntry
                        {
                            AppKey = app.AppKey,
                            ProcessName = app.ProcessName,
                            DisplayName = app.DisplayName,
                            ExecutablePath = app.ExecutablePath,
                            UploadBytes = app.UploadBytes,
                            DownloadBytes = app.DownloadBytes,
                            LastSeenUtc = app.LastSeenUtc
                        };
                    }
                    else
                    {
                        agg.UploadBytes += app.UploadBytes;
                        agg.DownloadBytes += app.DownloadBytes;
                        if (app.LastSeenUtc > agg.LastSeenUtc)
                            agg.LastSeenUtc = app.LastSeenUtc;
                        if (string.IsNullOrEmpty(agg.ExecutablePath) && !string.IsNullOrEmpty(app.ExecutablePath))
                            agg.ExecutablePath = app.ExecutablePath;
                        if (string.IsNullOrEmpty(agg.DisplayName) && !string.IsNullOrEmpty(app.DisplayName))
                            agg.DisplayName = app.DisplayName;
                    }
                }

                if (dayHasTraffic)
                    daysWithData++;
            }

            cursor = cursor.AddDays(1);
        }

        return (new List<DailyAppEntry>(merged.Values), daysWithData);
    }

    /// <summary>
    /// 导出当前视图或历史日流量为 UTF-8 BOM CSV（Excel 双击直接打开中文不乱码）。
    /// </summary>
    public void ExportCsv(string filePath, string date, IEnumerable<TrafficDisplayItem> items, bool isLiveView)
    {
        var sb = new StringBuilder(4096);
        if (isLiveView)
        {
            sb.AppendLine("日期,软件名称,进程名,PID/状态,实时上行(B/s),实时下行(B/s),累计上行(Bytes),累计下行(Bytes),累计总计(Bytes),累计上行(易读),累计下行(易读),累计总计(易读),可执行文件路径");
        }
        else
        {
            sb.AppendLine("日期,软件名称,进程名,当日上行(Bytes),当日下行(Bytes),当日总计(Bytes),当日上行(易读),当日下行(易读),当日总计(易读),可执行文件路径");
        }

        foreach (var item in items)
        {
            if (isLiveView)
            {
                sb.AppendLine(string.Join(",",
                    Csv(date),
                    Csv(item.DisplayName),
                    Csv(item.ProcessName),
                    Csv(item.PidLabel),
                    item.UploadSpeedBps,
                    item.DownloadSpeedBps,
                    item.PeriodUploadBytes,
                    item.PeriodDownloadBytes,
                    item.PeriodTotalBytes,
                    Csv(ByteFormatter.FormatBytes(item.PeriodUploadBytes)),
                    Csv(ByteFormatter.FormatBytes(item.PeriodDownloadBytes)),
                    Csv(ByteFormatter.FormatBytes(item.PeriodTotalBytes)),
                    Csv(item.ExecutablePath)));
            }
            else
            {
                sb.AppendLine(string.Join(",",
                    Csv(date),
                    Csv(item.DisplayName),
                    Csv(item.ProcessName),
                    item.PeriodUploadBytes,
                    item.PeriodDownloadBytes,
                    item.PeriodTotalBytes,
                    Csv(ByteFormatter.FormatBytes(item.PeriodUploadBytes)),
                    Csv(ByteFormatter.FormatBytes(item.PeriodDownloadBytes)),
                    Csv(ByteFormatter.FormatBytes(item.PeriodTotalBytes)),
                    Csv(item.ExecutablePath)));
            }
        }

        // UTF-8 with BOM，确保 Windows Excel 正确识别中文
        File.WriteAllText(filePath, sb.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
    }

    private string GetDailyPath(string date) => Path.Combine(_dataDir, $"{date}.json");

    private static bool IsPastDate(string date)
    {
        return DateTime.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt) &&
               dt.Date < DateTime.Today;
    }

    private static bool HasAnyTraffic(DailyTrafficFile file)
    {
        foreach (var app in file.Apps.Values)
        {
            if (app.TotalBytes > 0)
                return true;
        }
        return false;
    }

    private void TrimPastCacheIfNeeded()
    {
        if (_pastDailyCache.Count <= MaxPastCacheDays)
            return;

        string cutoff = DateTime.Today.AddDays(-45).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        foreach (var key in _pastDailyCache.Keys)
        {
            if (string.CompareOrdinal(key, cutoff) < 0)
                _pastDailyCache.TryRemove(key, out _);
        }
    }

    private static DailyTrafficFile? ReadDailyFromDisk(string path)
    {
        if (!File.Exists(path))
            return null;

        try
        {
            var file = DeserializeJsonFromFile<DailyTrafficFile>(path, DailyFileSerializer);
            if (file != null)
            {
                var normalized = new Dictionary<string, DailyAppEntry>(
                    file.Apps?.Count ?? 0,
                    StringComparer.OrdinalIgnoreCase);
                if (file.Apps != null)
                {
                    foreach (var kv in file.Apps)
                    {
                        if (kv.Value != null)
                            normalized[kv.Key] = kv.Value;
                    }
                }
                file.Apps = normalized;
            }
            return file;
        }
        catch
        {
            return null;
        }
    }

    private static T? DeserializeJsonFromFile<T>(string path, DataContractJsonSerializer serializer) where T : class
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 4096);
        return serializer.ReadObject(stream) as T;
    }

    private static void WriteJsonAtomic<T>(string targetPath, T value, DataContractJsonSerializer serializer)
    {
        string tempPath = $"{targetPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var stream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 8192))
            using (var writer = JsonReaderWriterFactory.CreateJsonWriter(stream, Encoding.UTF8, ownsStream: false, indent: true, indentChars: "  "))
            {
                serializer.WriteObject(writer, value);
                writer.Flush();
            }

            if (!MoveFileExW(tempPath, targetPath, MOVEFILE_REPLACE_EXISTING))
            {
                if (File.Exists(targetPath))
                    File.Delete(targetPath);
                File.Move(tempPath, targetPath);
            }
        }
        catch
        {
            try
            {
                if (File.Exists(tempPath))
                    File.Delete(tempPath);
            }
            catch
            {
                // 忽略临时文件清理失败
            }
            throw;
        }
    }

    private static string Csv(string? value)
    {
        string text = value ?? string.Empty;
        if (text.IndexOfAny(CsvSpecialChars) >= 0)
        {
            return $"\"{text.Replace("\"", "\"\"")}\"";
        }
        return text;
    }
}
