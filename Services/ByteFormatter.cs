namespace NetFlowLite.Services;

/// <summary>
/// 易读字节与实时速率格式化工具。
/// </summary>
public static class ByteFormatter
{
    private static readonly string[] SizeUnits = { "B", "KB", "MB", "GB", "TB" };

    public static string FormatBytes(long bytes)
    {
        if (bytes <= 0)
            return "0 B";

        double value = bytes;
        int unitIndex = 0;
        while (value >= 1024.0 && unitIndex < SizeUnits.Length - 1)
        {
            value /= 1024.0;
            unitIndex++;
        }

        return unitIndex == 0
            ? $"{value:0} {SizeUnits[unitIndex]}"
            : value >= 100 ? $"{value:0.0} {SizeUnits[unitIndex]}" : $"{value:0.00} {SizeUnits[unitIndex]}";
    }

    public static string FormatSpeed(long bytesPerSecond)
    {
        if (bytesPerSecond <= 0)
            return "0 B/s";

        return $"{FormatBytes(bytesPerSecond)}/s";
    }

    /// <summary>
    /// 托盘悬停文本使用的紧凑格式（防止超出 63/127 字符限制）。
    /// </summary>
    public static string FormatCompactSpeed(long bytesPerSecond)
    {
        if (bytesPerSecond <= 0)
            return "0 B/s";

        double value = bytesPerSecond;
        int unitIndex = 0;
        while (value >= 1024.0 && unitIndex < SizeUnits.Length - 1)
        {
            value /= 1024.0;
            unitIndex++;
        }

        return unitIndex == 0
            ? $"{value:0}B/s"
            : $"{value:0.0}{SizeUnits[unitIndex]}/s";
    }
}
