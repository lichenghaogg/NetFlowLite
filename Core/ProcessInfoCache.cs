using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace NetFlowLite.Core;

public sealed record ProcessMetadata(
    int Pid,
    string AppKey,
    string ProcessName,
    string DisplayName,
    string ExecutablePath,
    long StartTimeTicks,
    DateTime CachedAtUtc);

/// <summary>
/// 高效进程元信息解析与缓存（使用 QueryFullProcessImageNameW，低开销、支持跨位数查询）。
/// </summary>
public sealed class ProcessInfoCache
{
    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;

    private readonly ConcurrentDictionary<int, ProcessMetadata> _pidCache = new();
    private readonly ConcurrentDictionary<string, string> _displayNameByPath = new(StringComparer.OrdinalIgnoreCase);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint desiredAccess, bool inheritHandle, int processId);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool QueryFullProcessImageNameW(
        IntPtr hProcess,
        uint flags,
        StringBuilder exeName,
        ref uint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetProcessTimes(
        IntPtr hProcess,
        out long creationTime,
        out long exitTime,
        out long kernelTime,
        out long userTime);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    public ProcessMetadata Resolve(int pid)
    {
        if (pid == 0)
        {
            return new ProcessMetadata(0, "system:idle", "Idle", "System Idle / 系统空闲", string.Empty, 0, DateTime.UtcNow);
        }

        if (pid == 4)
        {
            return new ProcessMetadata(4, "system:kernel", "System", "Windows 内核 (System)", string.Empty, 0, DateTime.UtcNow);
        }

        DateTime now = DateTime.UtcNow;
        if (_pidCache.TryGetValue(pid, out var cached))
        {
            // 缓存 5 秒内直接命中，减少 OpenProcess 系统调用
            if ((now - cached.CachedAtUtc).TotalSeconds < 5)
            {
                return cached;
            }

            // 校验是否发生 PID 复用：若创建时间一致，仅续期缓存
            if (TryGetProcessCreationTime(pid, out long currentCreation) &&
                currentCreation == cached.StartTimeTicks &&
                currentCreation != 0)
            {
                var refreshed = cached with { CachedAtUtc = now };
                _pidCache[pid] = refreshed;
                return refreshed;
            }
        }

        var resolved = QueryProcessInfo(pid, now, cached);
        _pidCache[pid] = resolved;
        return resolved;
    }

    /// <summary>
    /// 定期清理长时间未刷新且已退出的进程缓存，防止内存缓慢增长。
    /// </summary>
    public void PruneStaleEntries(HashSet<int> activePids)
    {
        DateTime threshold = DateTime.UtcNow.AddMinutes(-10);
        foreach (var kv in _pidCache)
        {
            if (!activePids.Contains(kv.Key) && kv.Value.CachedAtUtc < threshold)
            {
                _pidCache.TryRemove(kv.Key, out _);
            }
        }
    }

    private ProcessMetadata QueryProcessInfo(int pid, DateTime now, ProcessMetadata? previous)
    {
        string exePath = string.Empty;
        string processName = string.Empty;
        long creationTime = 0;

        IntPtr handle = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (handle != IntPtr.Zero)
        {
            try
            {
                var sb = new StringBuilder(1024);
                uint size = (uint)sb.Capacity;
                if (QueryFullProcessImageNameW(handle, 0, sb, ref size))
                {
                    exePath = sb.ToString();
                    processName = Path.GetFileNameWithoutExtension(exePath);
                }

                GetProcessTimes(handle, out creationTime, out _, out _, out _);
            }
            finally
            {
                CloseHandle(handle);
            }
        }

        // 若进程已经瞬时退出，尝试退回到 Process.GetProcessById 或保留上次缓存
        if (string.IsNullOrEmpty(processName))
        {
            try
            {
                using var proc = Process.GetProcessById(pid);
                processName = proc.ProcessName;
            }
            catch
            {
                if (previous != null)
                {
                    return previous with { CachedAtUtc = now };
                }

                processName = $"PID-{pid}";
            }
        }

        string displayName = ResolveDisplayName(exePath, processName);
        string appKey = !string.IsNullOrWhiteSpace(exePath)
            ? exePath.ToLowerInvariant()
            : $"name:{processName.ToLowerInvariant()}";

        return new ProcessMetadata(pid, appKey, processName, displayName, exePath, creationTime, now);
    }

    private static bool TryGetProcessCreationTime(int pid, out long creationTime)
    {
        creationTime = 0;
        IntPtr handle = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (handle == IntPtr.Zero)
            return false;

        try
        {
            return GetProcessTimes(handle, out creationTime, out _, out _, out _);
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    private string ResolveDisplayName(string exePath, string processName)
    {
        if (string.IsNullOrWhiteSpace(exePath))
            return processName;

        return _displayNameByPath.GetOrAdd(exePath, path =>
        {
            try
            {
                var info = FileVersionInfo.GetVersionInfo(path);
                string? desc = info.FileDescription?.Trim();
                if (!string.IsNullOrWhiteSpace(desc) && desc!.Length <= 48)
                    return desc;

                string? prod = info.ProductName?.Trim();
                if (!string.IsNullOrWhiteSpace(prod) && prod!.Length <= 48)
                    return prod;
            }
            catch
            {
                // 忽略无权限读取版本信息的系统保护进程
            }

            return processName;
        });
    }
}
