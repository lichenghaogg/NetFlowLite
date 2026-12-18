using System.Diagnostics;
using System.Runtime.InteropServices;

namespace NetFlowLite.Core;

public enum MonitorState
{
    Stopped,
    Running,
    RequiresAdmin,
    Error
}

/// <summary>
/// 基于 Windows 原生 ETW (System Logger 模式) 的零驱动内核网络流量采集器。
/// 支持 IPv4 / IPv6 的 TCP 与 UDP 上下行字节统计，精确到进程 PID。
/// 消费线程内采用 Buffer 级本地批量累加，大幅减少高带宽下的并发查表与原子总线锁开销。
/// </summary>
public sealed class EtwNetworkMonitor : IDisposable
{
    private const string SessionName = "NetFlowLite-Kernel-Net-Session";
    private static readonly Guid SessionGuid = new("d87d3c61-9b14-4d28-9f5c-618a74c2e109");
    private const int BatchFlushEventThreshold = 512;
    private const int BatchDictTrimThreshold = 128;

    private sealed class BatchBucket
    {
        public long Upload;
        public long Download;
    }

    private readonly Action<int, long, long> _onTrafficBatch;
    private volatile bool _ignoreLoopback;

    private ulong _sessionHandle;
    private ulong _traceHandle = EtwNative.INVALID_PROCESSTRACE_HANDLE;
    private Thread? _processThread;
    private volatile bool _stopRequested;
    private long _eventsLostCount;

    // 以下批量累加状态仅由单一 ETW 消费线程访问，无需加锁与原子指令
    private readonly Dictionary<int, BatchBucket> _localBatch = new(32);
    private int _lastBatchPid = -1;
    private BatchBucket? _lastBatchBucket;
    private int _pendingEventCount;

    // 必须保持委托强引用，防止在非托管回调期间被 GC 回收
    private EtwNative.EventRecordCallback? _eventCallback;
    private EtwNative.BufferCallback? _bufferCallback;

    public MonitorState State { get; private set; } = MonitorState.Stopped;
    public string StatusMessage { get; private set; } = "未启动";
    public long EventsLostCount => Interlocked.Read(ref _eventsLostCount);

    public EtwNetworkMonitor(Action<int, long, long> onTrafficBatch, bool ignoreLoopback)
    {
        _onTrafficBatch = onTrafficBatch;
        _ignoreLoopback = ignoreLoopback;

        // 启动前验证 x64 结构体精确尺寸，防止任何平台偏移错误
        if (IntPtr.Size == 8)
        {
            Debug.Assert(Marshal.SizeOf<EtwNative.EVENT_TRACE_PROPERTIES>() == 120);
            Debug.Assert(Marshal.SizeOf<EtwNative.EVENT_TRACE_LOGFILEW>() == 448);
            Debug.Assert(Marshal.SizeOf<EtwNative.EVENT_RECORD>() == 112);
        }
    }

    public void SetIgnoreLoopback(bool ignore)
    {
        _ignoreLoopback = ignore;
    }

    public bool Start()
    {
        if (State == MonitorState.Running)
            return true;

        _stopRequested = false;
        _localBatch.Clear();
        _lastBatchPid = -1;
        _lastBatchBucket = null;
        _pendingEventCount = 0;

        // 先尝试清理上次可能异常退出的残留会话
        StopExistingSession();

        int propsSize = Marshal.SizeOf<EtwNative.EVENT_TRACE_PROPERTIES>();
        int nameBytes = (SessionName.Length + 1) * 2;
        int totalBufferSize = propsSize + Math.Max(nameBytes, 1024);

        IntPtr propsPtr = Marshal.AllocHGlobal(totalBufferSize);
        try
        {
            ZeroMemory(propsPtr, totalBufferSize);

            var props = new EtwNative.EVENT_TRACE_PROPERTIES
            {
                Wnode = new EtwNative.WNODE_HEADER
                {
                    BufferSize = (uint)totalBufferSize,
                    Guid = SessionGuid,
                    ClientContext = 1, // QPC 高精度时钟
                    Flags = EtwNative.WNODE_FLAG_TRACED_GUID
                },
                BufferSize = 128,      // 每缓冲区 128 KB，降低高带宽突发下的切页频率
                MinimumBuffers = 8,
                MaximumBuffers = 128,  // 上限 16 MB，防止高速下载遇 GC 停顿时丢事件
                FlushTimer = 1,        // 每 1 秒强制刷新实时事件，保证界面响应顺滑
                LogFileMode = EtwNative.EVENT_TRACE_REAL_TIME_MODE | EtwNative.EVENT_TRACE_SYSTEM_LOGGER_MODE,
                EnableFlags = EtwNative.EVENT_TRACE_FLAG_NETWORK_TCPIP,
                LogFileNameOffset = 0,
                LoggerNameOffset = (uint)propsSize
            };

            Marshal.StructureToPtr(props, propsPtr, false);

            uint status = EtwNative.StartTraceW(out _sessionHandle, SessionName, propsPtr);
            if (status == EtwNative.ERROR_ALREADY_EXISTS)
            {
                StopExistingSession();
                status = EtwNative.StartTraceW(out _sessionHandle, SessionName, propsPtr);
            }

            if (status == EtwNative.ERROR_ACCESS_DENIED)
            {
                State = MonitorState.RequiresAdmin;
                StatusMessage = "需要管理员权限才能读取系统内核网络流量";
                return false;
            }

            if (status != EtwNative.ERROR_SUCCESS)
            {
                State = MonitorState.Error;
                StatusMessage = $"启动 ETW 会话失败（错误码 {status}）";
                return false;
            }
        }
        finally
        {
            Marshal.FreeHGlobal(propsPtr);
        }

        _eventCallback = HandleEventRecord;
        _bufferCallback = HandleBufferCallback;

        IntPtr loggerNamePtr = Marshal.StringToHGlobalUni(SessionName);
        try
        {
            var logFile = new EtwNative.EVENT_TRACE_LOGFILEW
            {
                LogFileName = IntPtr.Zero,
                LoggerName = loggerNamePtr,
                ProcessTraceMode = EtwNative.PROCESS_TRACE_MODE_REAL_TIME | EtwNative.PROCESS_TRACE_MODE_EVENT_RECORD,
                EventRecordCallback = Marshal.GetFunctionPointerForDelegate(_eventCallback),
                BufferCallback = Marshal.GetFunctionPointerForDelegate(_bufferCallback)
            };

            _traceHandle = EtwNative.OpenTraceW(ref logFile);
            if (_traceHandle == EtwNative.INVALID_PROCESSTRACE_HANDLE)
            {
                int err = Marshal.GetLastWin32Error();
                StopExistingSession();
                State = err == EtwNative.ERROR_ACCESS_DENIED ? MonitorState.RequiresAdmin : MonitorState.Error;
                StatusMessage = $"打开 ETW 实时流失败（错误码 {err}）";
                return false;
            }
        }
        finally
        {
            Marshal.FreeHGlobal(loggerNamePtr);
        }

        State = MonitorState.Running;
        StatusMessage = "实时内核监控中";

        _processThread = new Thread(ProcessTraceLoop)
        {
            Name = "NetFlowLite-ETW-Consumer",
            IsBackground = true,
            Priority = ThreadPriority.AboveNormal
        };
        _processThread.Start();

        return true;
    }

    private void ProcessTraceLoop()
    {
        try
        {
            ulong[] handles = { _traceHandle };
            uint status = EtwNative.ProcessTrace(handles, 1, IntPtr.Zero, IntPtr.Zero);
            FlushLocalBatch();

            if (!_stopRequested &&
                status != EtwNative.ERROR_SUCCESS &&
                status != EtwNative.ERROR_CANCELLED &&
                status != EtwNative.ERROR_CTX_CLOSE_PENDING)
            {
                State = MonitorState.Error;
                StatusMessage = $"ETW 监听中断（错误码 {status}）";
            }
        }
        catch (Exception ex)
        {
            FlushLocalBatch();
            if (!_stopRequested)
            {
                State = MonitorState.Error;
                StatusMessage = $"ETW 采集异常：{ex.Message}";
            }
        }
    }

    private uint HandleBufferCallback(ref EtwNative.EVENT_TRACE_LOGFILEW logFile)
    {
        FlushLocalBatch();

        if (logFile.EventsLost > 0)
        {
            Interlocked.Exchange(ref _eventsLostCount, logFile.EventsLost);
        }

        return _stopRequested ? 0u : 1u;
    }

    private unsafe void HandleEventRecord(ref EtwNative.EVENT_RECORD record)
    {
        if (_stopRequested)
            return;

        // 先检查单字节 Opcode，快速剪枝 Connect/Disconnect/Retransmit 等大量非收发控制事件，再做 16 字节 Guid 对比
        byte opcode = record.EventHeader.EventDescriptor.Opcode;
        bool isUpload;
        bool isIpv6;

        switch (opcode)
        {
            case EtwNative.OpcodeSendV4:
                isUpload = true;
                isIpv6 = false;
                break;
            case EtwNative.OpcodeRecvV4:
                isUpload = false;
                isIpv6 = false;
                break;
            case EtwNative.OpcodeSendV6:
                isUpload = true;
                isIpv6 = true;
                break;
            case EtwNative.OpcodeRecvV6:
                isUpload = false;
                isIpv6 = true;
                break;
            default:
                return;
        }

        Guid providerId = record.EventHeader.ProviderId;
        if (providerId != EtwNative.TcpIpGuid && providerId != EtwNative.UdpIpGuid)
            return;

        if (record.UserData == IntPtr.Zero || record.UserDataLength < 8)
            return;

        byte* data = (byte*)record.UserData;
        int pid = unchecked((int)*(uint*)data);
        uint size = *(uint*)(data + 4);

        if (size == 0)
            return;

        if (_ignoreLoopback)
        {
            if (!isIpv6 && record.UserDataLength >= 16)
            {
                // IPv4 daddr @ offset 8, saddr @ offset 12 (网络字节序首个字节为 127 即回环)
                if (data[8] == 127 || data[12] == 127)
                    return;
            }
            else if (isIpv6 && record.UserDataLength >= 40)
            {
                // IPv6 daddr @ offset 8 (16B), saddr @ offset 24 (16B)
                if (IsIpv6Loopback(data + 8) || IsIpv6Loopback(data + 24))
                    return;
            }
        }

        // 单槽最近 PID 缓存 + 线程本地非原子累加，减少高带宽下的哈希查表与总线锁竞争
        BatchBucket? bucket;
        if (pid == _lastBatchPid && _lastBatchBucket != null)
        {
            bucket = _lastBatchBucket;
        }
        else
        {
            if (!_localBatch.TryGetValue(pid, out bucket))
            {
                bucket = new BatchBucket();
                _localBatch[pid] = bucket;
            }
            _lastBatchPid = pid;
            _lastBatchBucket = bucket;
        }

        if (isUpload)
            bucket.Upload += size;
        else
            bucket.Download += size;

        if (++_pendingEventCount >= BatchFlushEventThreshold)
        {
            FlushLocalBatch();
        }
    }

    private void FlushLocalBatch()
    {
        if (_pendingEventCount == 0)
            return;

        _pendingEventCount = 0;

        foreach (var kv in _localBatch)
        {
            var bucket = kv.Value;
            long up = bucket.Upload;
            long down = bucket.Download;
            if (up > 0 || down > 0)
            {
                bucket.Upload = 0;
                bucket.Download = 0;
                _onTrafficBatch(kv.Key, up, down);
            }
        }

        if (_localBatch.Count > BatchDictTrimThreshold)
        {
            _localBatch.Clear();
            _lastBatchPid = -1;
            _lastBatchBucket = null;
        }
    }

    private static unsafe bool IsIpv6Loopback(byte* addr)
    {
        // ::1 => 前 15 字节为 0，第 16 字节为 1
        if (addr[15] != 1)
            return false;

        for (int i = 0; i < 15; i++)
        {
            if (addr[i] != 0)
                return false;
        }

        return true;
    }

    public void Stop()
    {
        _stopRequested = true;

        StopExistingSession();

        if (_traceHandle != EtwNative.INVALID_PROCESSTRACE_HANDLE)
        {
            EtwNative.CloseTrace(_traceHandle);
            _traceHandle = EtwNative.INVALID_PROCESSTRACE_HANDLE;
        }

        if (_processThread is { IsAlive: true })
        {
            _processThread.Join(1500);
        }

        _processThread = null;
        _sessionHandle = 0;

        if (State == MonitorState.Running)
        {
            State = MonitorState.Stopped;
            StatusMessage = "已停止监控";
        }
    }

    private void StopExistingSession()
    {
        int propsSize = Marshal.SizeOf<EtwNative.EVENT_TRACE_PROPERTIES>();
        int totalBufferSize = propsSize + 1024;
        IntPtr propsPtr = Marshal.AllocHGlobal(totalBufferSize);
        try
        {
            ZeroMemory(propsPtr, totalBufferSize);
            var props = new EtwNative.EVENT_TRACE_PROPERTIES
            {
                Wnode = new EtwNative.WNODE_HEADER
                {
                    BufferSize = (uint)totalBufferSize,
                    Guid = SessionGuid
                },
                LoggerNameOffset = (uint)propsSize
            };
            Marshal.StructureToPtr(props, propsPtr, false);

            EtwNative.ControlTraceW(0, SessionName, propsPtr, EtwNative.EVENT_TRACE_CONTROL_STOP);
        }
        finally
        {
            Marshal.FreeHGlobal(propsPtr);
        }
    }

    private static unsafe void ZeroMemory(IntPtr ptr, int size)
    {
        byte* p = (byte*)ptr;
        for (int i = 0; i < size; i++)
        {
            p[i] = 0;
        }
    }

    public void Dispose()
    {
        Stop();
    }
}
