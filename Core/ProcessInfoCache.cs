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
/// 高效进程元信息解析与缓存：
/// - 使用 QueryFullProcessImageNameW 低开销解析路径，不触发 Process.GetProcessById 全量进程枚举；
/// - 缓存续期采用原子时间戳更新（零堆分配、零字典写锁）；
/// - FileVersionInfo 友好名称异步读取并自动回填，避免阻塞主线程或结算线程；
/// - 对已退出/受保护进程启用负缓存退避，并限制缓存容量防止长期运行无限增长。
/// </summary>
public sealed class ProcessInfoCache
{
    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    private const int MaxDisplayNameCacheSize = 1024;
    private static readonly long NormalTtlTicks = TimeSpan.FromSeconds(5).Ticks;
    private static readonly long NegativeTtlTicks = TimeSpan.FromSeconds(15).Ticks;
    private static readonly long PruneAgeTicks = TimeSpan.FromMinutes(10).Ticks;

    private static readonly ProcessMetadata IdleMetadata = new(
        0, "system:idle", "Idle", "System Idle / 系统空闲", string.Empty, 0, DateTime.MinValue);

    private static readonly ProcessMetadata KernelMetadata = new(
        4, "system:kernel", "System", "Windows 内核 (System)", string.Empty, 0, DateTime.MinValue);

    private sealed class PidCacheEntry
    {
        public volatile ProcessMetadata Metadata;
        public long CheckedAtTicks;
        public readonly bool IsNegativeFallback;

        public PidCacheEntry(ProcessMetadata metadata, long checkedAtTicks, bool isNegativeFallback)
        {
            Metadata = metadata;
            CheckedAtTicks = checkedAtTicks;
            IsNegativeFallback = isNegativeFallback;
        }
    }

    private readonly ConcurrentDictionary<int, PidCacheEntry> _pidCache = new();
    private readonly ConcurrentDictionary<string, string> _displayNameByPath = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _pendingVersionLookup = new(StringComparer.OrdinalIgnoreCase);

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
            return IdleMetadata;

        if (pid == 4)
            return KernelMetadata;

        long nowTicks = DateTime.UtcNow.Ticks;
        if (_pidCache.TryGetValue(pid, out var entry))
        {
            long ttl = entry.IsNegativeFallback ? NegativeTtlTicks : NormalTtlTicks;
            if ((nowTicks - Interlocked.Read(ref entry.CheckedAtTicks)) < ttl)
            {
                return SyncResolvedDisplayName(entry);
            }

            // 校验是否发生 PID 复用：若创建时间一致，仅原子续期时间戳（零堆分配、零字典写入）
            var cachedMeta = entry.Metadata;
            if (cachedMeta.StartTimeTicks != 0 &&
                TryGetProcessCreationTime(pid, out long currentCreation) &&
                currentCreation == cachedMeta.StartTimeTicks)
            {
                Interlocked.Exchange(ref entry.CheckedAtTicks, nowTicks);
                return SyncResolvedDisplayName(entry);
            }
        }

        var (resolved, isNegative) = QueryProcessInfo(pid, nowTicks, entry?.Metadata);
        _pidCache[pid] = new PidCacheEntry(resolved, nowTicks, isNegative);
        return resolved;
    }

    /// <summary>
    /// 定期清理长时间未刷新且已退出的进程缓存，防止内存缓慢增长。
    /// </summary>
    public void PruneStaleEntries(HashSet<int> activePids)
    {
        long thresholdTicks = DateTime.UtcNow.Ticks - PruneAgeTicks;
        foreach (var kv in _pidCache)
        {
            if (!activePids.Contains(kv.Key) && Interlocked.Read(ref kv.Value.CheckedAtTicks) < thresholdTicks)
            {
                _pidCache.TryRemove(kv.Key, out _);
            }
        }

        if (_displayNameByPath.Count > MaxDisplayNameCacheSize)
        {
            // 软上限淘汰：仅保留当前仍活跃进程的路径名称，避免长期运行无限增长
            var keepPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in _pidCache)
            {
                string path = kv.Value.Metadata.ExecutablePath;
                if (!string.IsNullOrEmpty(path))
                    keepPaths.Add(path);
            }

            foreach (var key in _displayNameByPath.Keys)
            {
                if (!keepPaths.Contains(key))
                    _displayNameByPath.TryRemove(key, out _);
            }
        }
    }

    private ProcessMetadata SyncResolvedDisplayName(PidCacheEntry entry)
    {
        var meta = entry.Metadata;
        if (!string.IsNullOrEmpty(meta.ExecutablePath) &&
            _displayNameByPath.TryGetValue(meta.ExecutablePath, out var resolvedName) &&
            !string.Equals(meta.DisplayName, resolvedName, StringComparison.Ordinal))
        {
            var updated = meta with { DisplayName = resolvedName };
            entry.Metadata = updated;
            return updated;
        }

        return meta;
    }

    private (ProcessMetadata Metadata, bool IsNegative) QueryProcessInfo(int pid, long nowTicks, ProcessMetadata? previous)
    {
        string exePath = string.Empty;
        string processName = string.Empty;
        long creationTime = 0;

        IntPtr handle = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (handle != IntPtr.Zero)
        {
            try
            {
                var sb = new StringBuilder(512);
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

        // OpenProcess 失败（进程已瞬时退出或为受保护 PPL 进程）：
        // 绝不回退至高开销的 Process.GetProcessById（会触发全局进程快照与异常），而是复用旧缓存或短退避占位。
        if (string.IsNullOrEmpty(processName))
        {
            if (previous != null)
            {
                return (previous, true);
            }

            string fallbackName = $"PID-{pid}";
            var fallbackMeta = new ProcessMetadata(
                pid,
                $"name:pid-{pid}",
                fallbackName,
                fallbackName,
                string.Empty,
                0,
                new DateTime(nowTicks, DateTimeKind.Utc));
            return (fallbackMeta, true);
        }

        string displayName = GetOrScheduleDisplayName(exePath, processName);
        string appKey = !string.IsNullOrWhiteSpace(exePath)
            ? exePath.ToLowerInvariant()
            : $"name:{processName.ToLowerInvariant()}";

        var resolved = new ProcessMetadata(
            pid,
            appKey,
            processName,
            displayName,
            exePath,
            creationTime,
            new DateTime(nowTicks, DateTimeKind.Utc));

        return (resolved, false);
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

    private string GetOrScheduleDisplayName(string exePath, string processName)
    {
        if (string.IsNullOrWhiteSpace(exePath))
            return processName;

        if (_displayNameByPath.TryGetValue(exePath, out var cachedName))
            return cachedName;

        // 先立即返回进程名避免阻塞当前线程，后台线程池异步读取 PE 版本描述并回填缓存
        if (_pendingVersionLookup.TryAdd(exePath, 0))
        {
            ThreadPool.QueueUserWorkItem(static state =>
            {
                var (self, path, fallbackProcessName) = ((ProcessInfoCache, string, string))state!;
                try
                {
                    string resolved = fallbackProcessName;
                    try
                    {
                        var info = FileVersionInfo.GetVersionInfo(path);
                        string? desc = info.FileDescription?.Trim();
                        if (!string.IsNullOrWhiteSpace(desc) && desc!.Length <= 48)
                        {
                            resolved = desc;
                        }
                        else
                        {
                            string? prod = info.ProductName?.Trim();
                            if (!string.IsNullOrWhiteSpace(prod) && prod!.Length <= 48)
                                resolved = prod;
                        }
                    }
                    catch
                    {
                        // 忽略无权限读取版本信息的系统保护进程
                    }

                    self._displayNameByPath[path] = resolved;
                }
                finally
                {
                    self._pendingVersionLookup.TryRemove(path, out _);
                }
            }, (this, exePath, processName));
        }

        return processName;
    }
}
