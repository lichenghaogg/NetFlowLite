using System.Diagnostics;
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

    private System.Threading.Timer? _tickTimer;
    private int _tickInProgress;
    private int _uiDispatchScheduled;
    private int _autoStartBusy;
    private LiveTrafficSnapshot? _pendingUiSnapshot;
    private int _saveCountdownSeconds = 30;
    private volatile bool _isMainWindowActive;
    private bool _autoStartEnabled;
    private volatile bool _isShuttingDown;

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

        // 初始化轻量核心服务（零进程外调用、秒级冷启动）
        _storage = new StorageService();
        _settings = _storage.LoadSettings();
        _processCache = new ProcessInfoCache();
        _aggregator = new TrafficAggregator(_processCache);
        _iconService = new IconService();

        // 恢复今日历史累计流量
        var todayData = _storage.LoadDaily(_aggregator.CurrentDate);
        _aggregator.LoadTodayHistory(todayData);

        _aggregator.DayRolledOver += (_, rolledFile) => _storage.SaveDaily(rolledFile);
        _aggregator.AlertTriggered += alert =>
        {
            if (!_isShuttingDown)
            {
                Dispatcher.BeginInvoke(new Action(() => _trayManager?.ShowAlertBalloon(alert.Title, alert.Message, alert.IsWarning)));
            }
        };

        // 启动原生 ETW 内核网络流量监控（直接绑定批量写入方法组，零额外委托包装）
        _monitor = new EtwNetworkMonitor(_aggregator.RecordBatch, _settings.IgnoreLoopback);
        _monitor.Start();

        // 初始化系统托盘（开机静默启动时不预先创建 MainWindow，大幅节省启动耗时与常驻内存）
        _trayManager = new TrayIconManager();
        _trayManager.ToggleMainWindowRequested += ToggleMainWindow;
        _trayManager.OpenSettingsRequested += OpenSettingsDialog;
        _trayManager.ExportCsvRequested += () => GetOrCreateMainWindow().ExportCurrentViewCsv();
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

    private MainWindow GetOrCreateMainWindow()
    {
        if (_mainWindow != null)
            return _mainWindow;

        var win = new MainWindow(
            _settings!,
            _storage!,
            _aggregator!,
            _monitor!,
            _iconService!,
            _autoStartEnabled);
        win.AutoStartToggled += HandleAutoStartToggle;
        win.OpenSettingsRequested += OpenSettingsDialog;
        win.RestartAsAdminRequested += HandleRestartAsAdmin;
        win.IsVisibleChanged += (_, _) => UpdateMainWindowActiveFlag(win);
        win.StateChanged += (_, _) =>
        {
            bool wasActive = _isMainWindowActive;
            UpdateMainWindowActiveFlag(win);
            // 从最小化恢复时立即补刷一次完整列表快照，确保无 1 秒等待感
            if (!wasActive && _isMainWindowActive && _aggregator != null && _settings != null)
            {
                win.ApplyLiveSnapshot(_aggregator.GetDisplaySnapshot(_settings));
            }
        };
        win.Closed += (_, _) => _isMainWindowActive = false;

        _mainWindow = win;
        UpdateMainWindowActiveFlag(win);
        return _mainWindow;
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

    private void OpenSettingsDialog()
    {
        if (_settings == null || _storage == null || _iconService == null)
            return;

        var owner = _mainWindow is { IsVisible: true } ? _mainWindow : null;
        var dlg = new AlertSettingsWindow(_settings, _iconService.AppWindowIcon)
        {
            Owner = owner
        };

        if (dlg.ShowDialog() == true)
        {
            _monitor?.SetIgnoreLoopback(_settings.IgnoreLoopback);
            var storage = _storage;
            var settings = _settings;
            Task.Run(() => storage.SaveSettings(settings));
            _mainWindow?.SetFooterHint("设置已保存并立即生效");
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
}
