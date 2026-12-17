using System.IO;
using System.Text;
using System.Text.Json;
using NetFlowLite.Core;
using NetFlowLite.Models;

namespace NetFlowLite.Services;

/// <summary>
/// 本地轻量 JSON 持久化与 CSV 导出服务（数据目录位于 %LocalAppData%\NetFlowLite）。
/// </summary>
public sealed class StorageService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    private readonly string _rootDir;
    private readonly string _dataDir;
    private readonly string _settingsPath;

    public string RootDirectory => _rootDir;
    public string DataDirectory => _dataDir;

    public StorageService()
    {
        _rootDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "NetFlowLite");
        _dataDir = Path.Combine(_rootDir, "data");
        _settingsPath = Path.Combine(_rootDir, "settings.json");

        Directory.CreateDirectory(_rootDir);
        Directory.CreateDirectory(_dataDir);
    }

    public AppSettings LoadSettings()
    {
        try
        {
            if (File.Exists(_settingsPath))
            {
                string json = File.ReadAllText(_settingsPath, Encoding.UTF8);
                var settings = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions);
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
        try
        {
            string json = JsonSerializer.Serialize(settings, JsonOptions);
            WriteFileAtomic(_settingsPath, json);
        }
        catch
        {
            // 忽略瞬时文件占用
        }
    }

    public DailyTrafficFile? LoadDaily(string date)
    {
        string path = GetDailyPath(date);
        if (!File.Exists(path))
            return null;

        try
        {
            string json = File.ReadAllText(path, Encoding.UTF8);
            return JsonSerializer.Deserialize<DailyTrafficFile>(json, JsonOptions);
        }
        catch
        {
            return null;
        }
    }

    public void SaveDaily(DailyTrafficFile file)
    {
        if (string.IsNullOrWhiteSpace(file.Date))
            return;

        try
        {
            string path = GetDailyPath(file.Date);
            string json = JsonSerializer.Serialize(file, JsonOptions);
            WriteFileAtomic(path, json);
        }
        catch
        {
            // 避免因杀软短暂锁文件导致崩溃
        }
    }

    /// <summary>
    /// 获取所有已保存的日期列表（降序，始终包含今天）。
    /// </summary>
    public List<string> GetAvailableDates(string todayDate)
    {
        var dates = new HashSet<string>(StringComparer.Ordinal) { todayDate };

        try
        {
            foreach (string file in Directory.EnumerateFiles(_dataDir, "*.json"))
            {
                string name = Path.GetFileNameWithoutExtension(file);
                if (DateOnly.TryParseExact(name, "yyyy-MM-dd", out _))
                {
                    dates.Add(name);
                }
            }
        }
        catch
        {
            // 忽略目录枚举异常
        }

        return dates.OrderByDescending(d => d, StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// 导出当前视图或历史日流量为 UTF-8 BOM CSV（Excel 双击直接打开中文不乱码）。
    /// </summary>
    public void ExportCsv(string filePath, string date, IEnumerable<TrafficDisplayItem> items, bool isLiveView)
    {
        var sb = new StringBuilder();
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

    private static void WriteFileAtomic(string targetPath, string content)
    {
        string tempPath = $"{targetPath}.tmp";
        File.WriteAllText(tempPath, content, new UTF8Encoding(false));
        File.Move(tempPath, targetPath, overwrite: true);
    }

    private static string Csv(string? value)
    {
        string text = value ?? string.Empty;
        if (text.Contains(',') || text.Contains('"') || text.Contains('\n') || text.Contains('\r'))
        {
            return $"\"{text.Replace("\"", "\"\"")}\"";
        }
        return text;
    }
}
