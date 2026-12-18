using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;
using NetFlowLite.Core;
using NetFlowLite.Models;
using NetFlowLite.Services;
using NetFlowLite.UI;

namespace NetFlowLite;

public partial class App : System.Windows.Application
{
    private const string SingleInstanceMutexName = "Local\\NetFlowLite_SingleInstance_Mutex_v1";
    private const string ActivateEventName = "Local\\NetFlowLite_Activate_Event_v1";
    private static readonly TimeSpan HiddenWindowDisposeDelay = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan PostDisposeMemoryTrimDelay = TimeSpan.FromMilliseconds(350);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetProcessWorkingSetSize(
        IntPtr hProcess,
        IntPtr dwMinimumWorkingSetSize,
        IntPtr dwMaximumWorkingSetSize);

    private Mutex? _instanceMutex;
    private EventWaitHandle? _activateEvent;
    private CancellationTokenSource? _activateListenerCts;

    private StorageService? _storage;
    private AppSettings? _settings;
    private ProcessInfoCache? _processCache;
    private TrafficAggregator? _aggregator;
    private EtwNetworkMonitor? _monitor;
    private IconService? _iconService;
    private TrayIconManager? _trayManager;
    private MainWindow? _mainWindow;
    private AlertHistoryWindow? _alertHistoryWindow;
    private MainWindowViewState? _savedMainWindowState;
    private DispatcherTimer? _windowDisposeTimer;
    private DispatcherTimer? _memoryTrimTimer;

    private System.Threading.Timer? _tickTimer;
    private int _tickInProgress;
    private int _uiDispatchScheduled;
    private int _autoStartBusy;
    private int _activeModalDialogCount;
    private int _unreadAlertCount;
    private LiveTrafficSnapshot? _pendingUiSnapshot;
    private int _saveCountdownSeconds = 30;
    private volatile bool _isMainWindowActive;
    private bool _autoStartEnabled;
    private volatile bool _isShuttingDown;

    public App()
    {
        AppDomain.CurrentDomain.UnhandledException += (_, exArgs) =>
            WriteCrashLog("AppDomain", exArgs.ExceptionObject as Exception);
        DispatcherUnhandledException += (_, exArgs) =>
            WriteCrashLog("Dispatcher", exArgs.Exception);
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        bool startMinimized = e.Args.Any(a =>
            string.Equals(a, "--minimized", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(a, "-m", StringComparison.OrdinalIgnoreCase));

        // 单实例检查：已有实例运行时，发信号唤起其主窗口并退出当前新进程
        _instanceMutex = new Mutex(true, SingleInstanceMutexName, out bool createdNew);
        if (!createdNew)
        {
            try
            {
                using var existingEvent = EventWaitHandle.OpenExisting(ActivateEventName);
                existingEvent.Set();
            }
            catch
            {
                // 忽略已有实例正在退出时的竞态
            }

            Shutdown();
            return;
        }

        StartSingleInstanceListener();

        // 初始化轻量核心服务（零进程外调用、秒级冷启动；IconService 延迟到首次建窗时按需创建以减少静默启动内存）
        _storage = new StorageService();
        _settings = _storage.LoadSettings();
        _processCache = new ProcessInfoCache();
        _aggregator = new TrafficAggregator(_processCache);

        // 恢复今日历史累计流量
        var todayData = _storage.LoadDaily(_aggregator.CurrentDate);
        _aggregator.LoadTodayHistory(todayData);

        _aggregator.DayRolledOver += (_, rolledFile) => _storage.SaveDaily(rolledFile);
        _aggregator.AlertTriggered += alert =>
        {
            if (_isShuttingDown)
                return;

            var record = alert.ToRecord();
            _storage.AppendAlertRecord(record);

            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (_isShuttingDown)
                    return;

                _trayManager?.ShowAlertBalloon(alert.Title, alert.Message, alert.IsWarning, isAlert: true);

                if (_alertHistoryWindow is { IsVisible: true })
                {
                    _alertHistoryWindow.PrependRecord(record);
                }
                else
                {
                    _unreadAlertCount++;
                    _mainWindow?.UpdateUnreadAlertCount(_unreadAlertCount);
                }
            }));
        };

        // 启动原生 ETW 内核网络流量监控（直接绑定批量写入方法组，零额外委托包装）
        _monitor = new EtwNetworkMonitor(_aggregator.RecordBatch, _settings.IgnoreLoopback);
        _monitor.Start();

        // 初始化系统托盘（开机静默启动时不预先创建 MainWindow，大幅节省启动耗时与常驻内存）
        _trayManager = new TrayIconManager();
        _trayManager.ToggleMainWindowRequested += ToggleMainWindow;
        _trayManager.OpenAlertHistoryRequested += OpenAlertHistoryWindow;
        _trayManager.OpenSettingsRequested += OpenSettingsDialog;
        _trayManager.ExportCsvRequested += HandleTrayExportCsv;
        _trayManager.AutoStartToggled += HandleAutoStartToggle;
        _trayManager.OpenDataFolderRequested += () =>
        {
            try
            {
                Process.Start(new ProcessStartInfo { FileName = _storage.RootDirectory, UseShellExecute = true });
            }
            catch
            {
                // 忽略资源管理器启动异常
            }
        };
        _trayManager.ExitRequested += ShutdownGracefully;

        // 异步单次查询开机自启状态（避免启动时同步阻塞 UI 线程拉起 schtasks.exe）
        Task.Run(() => AutoStartService.IsAutoStartEnabled()).ContinueWith(t =>
        {
            if (t.IsCompleted && !t.IsFaulted && !_isShuttingDown)
            {
                bool enabled = t.Result;
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    _autoStartEnabled = enabled;
                    _trayManager?.SyncAutoStartChecked(enabled);
                    _mainWindow?.SyncAutoStartUi(enabled);
                }));
            }
        });

        // 初始化主窗口隐藏后延迟销毁定时器与销毁后工作集修剪定时器
        _windowDisposeTimer = new DispatcherTimer
        {
            Interval = HiddenWindowDisposeDelay
        };
        _windowDisposeTimer.Tick += OnHiddenWindowDisposeTick;

        _memoryTrimTimer = new DispatcherTimer
        {
            Interval = PostDisposeMemoryTrimDelay
        };
        _memoryTrimTimer.Tick += OnPostDisposeMemoryTrimTick;

        // 监听系统关机/注销，确保退出前保存当日统计
        SessionEnding += (_, _) => PersistAndCleanup();

        if (!startMinimized)
        {
            var win = GetOrCreateMainWindow();
            _isMainWindowActive = true;
            var initialSnapshot = _aggregator.GetDisplaySnapshot(_settings);
            win.ApplyLiveSnapshot(initialSnapshot);
            win.ShowAndActivate();
        }

        // 将每秒结算与 30 秒按需落盘下沉至后台定时器，彻底解放 WPF UI 线程
        _tickTimer = new System.Threading.Timer(OnBackgroundTick, null, 250, 1000);
    }

    private IconService GetOrCreateIconService()
    {
        return _iconService ??= new IconService();
    }

    private MainWindow GetOrCreateMainWindow()
    {
        CancelHiddenWindowDispose();

        if (_mainWindow != null)
            return _mainWindow;

        var win = new MainWindow(
            _settings!,
            _storage!,
            _aggregator!,
            _monitor!,
            GetOrCreateIconService(),
            _autoStartEnabled,
            _unreadAlertCount,
            _savedMainWindowState);
        win.AutoStartToggled += HandleAutoStartToggle;
        win.OpenAlertHistoryRequested += OpenAlertHistoryWindow;
        win.OpenSettingsRequested += OpenSettingsDialog;
        win.RestartAsAdminRequested += HandleRestartAsAdmin;
        win.IsVisibleChanged += OnMainWindowIsVisibleChanged;
        win.StateChanged += OnMainWindowStateChanged;
        win.Closed += OnMainWindowClosed;

        _mainWindow = win;
        UpdateMainWindowActiveFlag(win);
        return _mainWindow;
    }

    private void OnMainWindowIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is not MainWindow win || !ReferenceEquals(win, _mainWindow))
            return;

        UpdateMainWindowActiveFlag(win);

        if (win.IsVisible)
        {
            CancelHiddenWindowDispose();
        }
        else if (!_isShuttingDown)
        {
            ScheduleHiddenWindowDispose();
        }
    }

    private void OnMainWindowStateChanged(object? sender, EventArgs e)
    {
        if (sender is not MainWindow win || !ReferenceEquals(win, _mainWindow))
            return;

        bool wasActive = _isMainWindowActive;
        UpdateMainWindowActiveFlag(win);
        // 从最小化恢复时立即补刷一次完整列表快照，确保无 1 秒等待感
        if (!wasActive && _isMainWindowActive && _aggregator != null && _settings != null)
        {
            win.ApplyLiveSnapshot(_aggregator.GetDisplaySnapshot(_settings));
        }
    }

    private void OnMainWindowClosed(object? sender, EventArgs e)
    {
        if (sender is MainWindow win && ReferenceEquals(win, _mainWindow))
        {
            DetachMainWindowHandlers(win);
            _mainWindow = null;
            _isMainWindowActive = false;
        }
    }

    private void DetachMainWindowHandlers(MainWindow win)
    {
        win.AutoStartToggled -= HandleAutoStartToggle;
        win.OpenAlertHistoryRequested -= OpenAlertHistoryWindow;
        win.OpenSettingsRequested -= OpenSettingsDialog;
        win.RestartAsAdminRequested -= HandleRestartAsAdmin;
        win.IsVisibleChanged -= OnMainWindowIsVisibleChanged;
        win.StateChanged -= OnMainWindowStateChanged;
        win.Closed -= OnMainWindowClosed;
    }

    private void ScheduleHiddenWindowDispose()
    {
        if (_isShuttingDown || _windowDisposeTimer == null)
            return;

        _memoryTrimTimer?.Stop();
        _windowDisposeTimer.Stop();
        _windowDisposeTimer.Start();
    }

    private void CancelHiddenWindowDispose()
    {
        _windowDisposeTimer?.Stop();
        _memoryTrimTimer?.Stop();
    }

    private void OnHiddenWindowDisposeTick(object? sender, EventArgs e)
    {
        _windowDisposeTimer?.Stop();

        if (_isShuttingDown)
            return;

        var win = _mainWindow;
        if (win == null || win.IsVisible)
            return;

        // 若当前存在关联模态对话框（如设置窗或 CSV 导出对话框），延后一个周期再检查
        if (_activeModalDialogCount > 0 || win.HasActiveDialog || win.OwnedWindows.Count > 0)
        {
            _windowDisposeTimer?.Start();
            return;
        }

        DisposeHiddenMainWindow(win);
    }

    private void DisposeHiddenMainWindow(MainWindow win)
    {
        try
        {
            _savedMainWindowState = win.CaptureViewState();
        }
        catch
        {
            // 忽略窗口状态读取异常
        }

        DetachMainWindowHandlers(win);
        _mainWindow = null;
        _isMainWindowActive = false;
        Volatile.Write(ref _pendingUiSnapshot, null);

        win.AllowRealClose = true;
        win.Close();

        // 同步释放图标与历史日期内存缓存，窗口再次打开时按需异步重载
        _iconService?.ClearCache();
        _storage?.ClearPastCache();

        // 等待 WPF 完成本帧 HwndSource / 视觉树清理后再执行 GC 与工作集修剪
        if (_memoryTrimTimer != null && !_isShuttingDown)
        {
            _memoryTrimTimer.Stop();
            _memoryTrimTimer.Start();
        }
    }

    private void OnPostDisposeMemoryTrimTick(object? sender, EventArgs e)
    {
        _memoryTrimTimer?.Stop();

        if (_isShuttingDown || _mainWindow != null || _alertHistoryWindow != null || _activeModalDialogCount > 0)
            return;

        try
        {
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
            SetProcessWorkingSetSize(GetCurrentProcess(), (IntPtr)(-1), (IntPtr)(-1));
        }
        catch
        {
            // 忽略内存修剪异常
        }
    }

    private void UpdateMainWindowActiveFlag(MainWindow win)
    {
        _isMainWindowActive = win.IsVisible && win.WindowState != WindowState.Minimized;
    }

    private void OnBackgroundTick(object? state)
    {
        if (_isShuttingDown || _aggregator == null || _settings == null || _monitor == null || _storage == null)
            return;

        if (Interlocked.CompareExchange(ref _tickInProgress, 1, 0) != 0)
            return;

        try
        {
            bool windowActive = _isMainWindowActive;
            var snapshot = _aggregator.Tick(_settings, includeItemList: windowActive);

            // 合并派发至 UI 线程：若上一帧 UI 仍在忙，只覆盖最新快照，杜绝 Dispatcher 队列积压
            Volatile.Write(ref _pendingUiSnapshot, snapshot);
            if (Interlocked.CompareExchange(ref _uiDispatchScheduled, 1, 0) == 0 && !_isShuttingDown)
            {
                Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(FlushUiTickUpdate));
            }

            _saveCountdownSeconds--;
            if (_saveCountdownSeconds <= 0)
            {
                _saveCountdownSeconds = 30;
                // 仅当距上次保存后有新流量变化时才在后台直接落盘，避免电脑空闲时反复写入 SSD
                if (_aggregator.IsDirty)
                {
                    var fileToSave = _aggregator.CreateTodaySnapshotForSave();
                    _storage.SaveDaily(fileToSave);
                }
            }
        }
        finally
        {
            Interlocked.Exchange(ref _tickInProgress, 0);
        }
    }

    private void FlushUiTickUpdate()
    {
        Interlocked.Exchange(ref _uiDispatchScheduled, 0);

        if (_isShuttingDown || _monitor == null)
            return;

        var snapshot = Volatile.Read(ref _pendingUiSnapshot);
        if (snapshot == null)
            return;

        _trayManager?.UpdateSpeedTooltip(
            snapshot.TotalUploadSpeedBps,
            snapshot.TotalDownloadSpeedBps,
            _monitor.State == MonitorState.Running);

        if (_mainWindow != null && _mainWindow.IsVisible && _mainWindow.WindowState != WindowState.Minimized)
        {
            _mainWindow.ApplyLiveSnapshot(snapshot);
        }
    }

    private void ToggleMainWindow()
    {
        if (_mainWindow != null && _mainWindow.IsVisible && _mainWindow.WindowState != WindowState.Minimized)
        {
            _mainWindow.Hide();
            _isMainWindowActive = false;
            return;
        }

        ShowMainWindow();
    }

    private void ShowMainWindow()
    {
        CancelHiddenWindowDispose();
        var win = GetOrCreateMainWindow();
        if (_aggregator != null && _settings != null)
        {
            // 展开窗口前立即拉取一份完整列表快照（不扰动 1 秒采样周期），确保首帧数据完整无延迟
            var snapshot = _aggregator.GetDisplaySnapshot(_settings);
            win.ApplyLiveSnapshot(snapshot);
        }

        win.ShowAndActivate();
        UpdateMainWindowActiveFlag(win);
    }

    private void HandleTrayExportCsv()
    {
        if (_mainWindow != null)
        {
            _mainWindow.ExportCurrentViewCsv();
            return;
        }

        if (_aggregator == null || _settings == null || _storage == null)
            return;

        // 主窗口未创建或已延迟销毁时，直接基于聚合器导出今日快照，无需为此重建 WPF 主窗口
        var snapshot = _aggregator.GetDisplaySnapshot(_settings);
        var items = new List<TrafficDisplayItem>(snapshot.Items.Count);
        for (int i = 0; i < snapshot.Items.Count; i++)
        {
            var item = snapshot.Items[i];
            if (_settings.HideZeroTraffic && item.TotalSpeedBps <= 0 && item.PeriodTotalBytes <= 0)
                continue;
            items.Add(item);
        }
        items.Sort((a, b) =>
        {
            int c = b.TotalSpeedBps.CompareTo(a.TotalSpeedBps);
            return c != 0 ? c : b.PeriodTotalBytes.CompareTo(a.PeriodTotalBytes);
        });

        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = "导出流量统计为 CSV",
            Filter = "CSV 表格文件 (*.csv)|*.csv",
            FileName = $"NetFlowLite_{snapshot.CurrentDate}.csv"
        };

        _activeModalDialogCount++;
        try
        {
            if (dialog.ShowDialog() == true)
            {
                try
                {
                    _storage.ExportCsv(dialog.FileName, snapshot.CurrentDate, items, isLiveView: true);
                    _trayManager?.ShowAlertBalloon("导出成功", $"已导出今日统计至 {Path.GetFileName(dialog.FileName)}", isWarning: false);
                }
                catch (Exception ex)
                {
                    _trayManager?.ShowAlertBalloon("导出失败", ex.Message, isWarning: true);
                }
            }
        }
        finally
        {
            _activeModalDialogCount--;
        }
    }

    private void OpenAlertHistoryWindow()
    {
        if (_storage == null || _isShuttingDown)
            return;

        _unreadAlertCount = 0;
        _mainWindow?.UpdateUnreadAlertCount(0);

        if (_alertHistoryWindow != null)
        {
            _alertHistoryWindow.ShowAndActivate();
            return;
        }

        var win = new AlertHistoryWindow(_storage, GetOrCreateIconService().AppWindowIcon);
        win.OpenSettingsRequested += OpenSettingsDialog;
        win.Closed += (_, _) =>
        {
            if (ReferenceEquals(_alertHistoryWindow, win))
            {
                win.OpenSettingsRequested -= OpenSettingsDialog;
                _alertHistoryWindow = null;
            }
        };

        _alertHistoryWindow = win;
        win.ShowAndActivate();
    }

    private void OpenSettingsDialog()
    {
        if (_settings == null || _storage == null)
            return;

        Window? owner = _alertHistoryWindow is { IsVisible: true, IsActive: true }
            ? _alertHistoryWindow
            : (_mainWindow is { IsVisible: true } ? _mainWindow : (_alertHistoryWindow is { IsVisible: true } ? _alertHistoryWindow : null));

        var dlg = new AlertSettingsWindow(_settings, GetOrCreateIconService().AppWindowIcon)
        {
            Owner = owner,
            WindowStartupLocation = owner != null ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen
        };

        _activeModalDialogCount++;
        try
        {
            if (dlg.ShowDialog() == true)
            {
                _monitor?.SetIgnoreLoopback(_settings.IgnoreLoopback);
                var storage = _storage;
                var settings = _settings;
                Task.Run(() => storage.SaveSettings(settings));
                _mainWindow?.SetFooterHint("设置已保存并立即生效");
            }
        }
        finally
        {
            _activeModalDialogCount--;
        }
    }

    private void HandleAutoStartToggle(bool enable)
    {
        if (Interlocked.CompareExchange(ref _autoStartBusy, 1, 0) != 0)
            return;

        _mainWindow?.SetFooterHint(enable ? "正在配置开机自启任务..." : "正在关闭开机自启任务...");

        Task.Run(() =>
        {
            var (success, message) = AutoStartService.SetAutoStart(enable);
            // 成功时直接使用目标状态，避免重复拉起一次 schtasks.exe /Query
            bool actualState = success ? enable : AutoStartService.IsAutoStartEnabled();
            return (success, message, actualState);
        }).ContinueWith(t =>
        {
            Interlocked.Exchange(ref _autoStartBusy, 0);
            if (_isShuttingDown || !t.IsCompleted || t.IsFaulted)
                return;

            var (success, message, actualState) = t.Result;
            Dispatcher.BeginInvoke(new Action(() =>
            {
                _autoStartEnabled = actualState;
                _trayManager?.SyncAutoStartChecked(actualState);
                _mainWindow?.SyncAutoStartUi(actualState);
                _mainWindow?.SetFooterHint(message);

                if (!success)
                {
                    if (_mainWindow is { IsVisible: true })
                    {
                        System.Windows.MessageBox.Show(_mainWindow, message, "开机自启设置", MessageBoxButton.OK, MessageBoxImage.Information);
                    }
                    else
                    {
                        _trayManager?.ShowAlertBalloon("开机自启设置", message, isWarning: true);
                    }
                }
            }));
        });
    }

    private void HandleRestartAsAdmin()
    {
        // 先保存今日数据、暂停监控并释放单实例互斥锁，让提权后的新实例可顺利接管
        _tickTimer?.Change(Timeout.Infinite, Timeout.Infinite);
        if (_aggregator != null && _storage != null)
        {
            if (_aggregator.IsDirty)
                _storage.SaveDaily(_aggregator.CreateTodaySnapshotForSave());
            if (_settings != null)
                _storage.SaveSettings(_settings);
        }

        _monitor?.Stop();
        ReleaseSingleInstanceHandles();

        if (AutoStartService.RestartAsAdministrator())
        {
            _trayManager?.Dispose();
            if (_mainWindow != null)
                _mainWindow.AllowRealClose = true;
            _isShuttingDown = true;
            Shutdown();
        }
        else
        {
            // 用户取消了 UAC：保留托盘与窗口，重新获取单实例锁并恢复原状态
            _instanceMutex = new Mutex(true, SingleInstanceMutexName, out _);
            StartSingleInstanceListener();
            _monitor?.Start();
            _tickTimer?.Change(1000, 1000);
            _mainWindow?.UpdateMonitorBanner(force: true);
        }
    }

    private void ReleaseSingleInstanceHandles()
    {
        _activateListenerCts?.Cancel();
        _activateListenerCts?.Dispose();
        _activateListenerCts = null;

        _activateEvent?.Dispose();
        _activateEvent = null;

        if (_instanceMutex != null)
        {
            try
            {
                _instanceMutex.ReleaseMutex();
            }
            catch
            {
                // 忽略非持有线程释放异常
            }
            _instanceMutex.Dispose();
            _instanceMutex = null;
        }
    }

    private void StartSingleInstanceListener()
    {
        _activateEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ActivateEventName);
        _activateListenerCts = new CancellationTokenSource();
        var activateEvent = _activateEvent;
        var cancelWaitHandle = _activateListenerCts.Token.WaitHandle;

        // 零轮询阻塞等待：仅在被新实例唤醒或应用退出时触发，平时 0% CPU 唤醒
        var listenerThread = new Thread(() =>
        {
            var handles = new WaitHandle[] { activateEvent, cancelWaitHandle };
            try
            {
                while (true)
                {
                    int signaled = WaitHandle.WaitAny(handles);
                    if (signaled == 0)
                    {
                        Dispatcher.BeginInvoke(new Action(ShowMainWindow));
                    }
                    else
                    {
                        break;
                    }
                }
            }
            catch (ObjectDisposedException)
            {
                // 退出清理期间正常结束
            }
        })
        {
            Name = "NetFlowLite-SingleInstance-Wait",
            IsBackground = true
        };
        listenerThread.Start();
    }

    private void ShutdownGracefully()
    {
        PersistAndCleanup();
        if (_alertHistoryWindow != null)
        {
            _alertHistoryWindow.Close();
            _alertHistoryWindow = null;
        }
        if (_mainWindow != null)
        {
            _mainWindow.AllowRealClose = true;
            _mainWindow.Close();
        }
        Shutdown();
    }

    private void PersistAndCleanup()
    {
        if (_isShuttingDown)
            return;
        _isShuttingDown = true;

        _windowDisposeTimer?.Stop();
        _memoryTrimTimer?.Stop();

        _tickTimer?.Dispose();
        _tickTimer = null;

        if (_aggregator != null && _storage != null)
        {
            if (_aggregator.IsDirty)
                _storage.SaveDaily(_aggregator.CreateTodaySnapshotForSave());
            if (_settings != null)
                _storage.SaveSettings(_settings);
        }

        _monitor?.Stop();
        _trayManager?.Dispose();
        ReleaseSingleInstanceHandles();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        PersistAndCleanup();
        base.OnExit(e);
    }

    private static void WriteCrashLog(string source, Exception? ex)
    {
        if (ex == null)
            return;

        try
        {
            string logPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "NetFlowLite_crash.log");
            File.WriteAllText(logPath, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] [{source}]\r\n{ex}\r\n");
        }
        catch
        {
            // 忽略写日志异常
        }
    }
}
