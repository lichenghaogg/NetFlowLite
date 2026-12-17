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

    private DispatcherTimer? _tickTimer;
    private int _saveCountdownSeconds = 30;
    private bool _autoStartEnabled;
    private bool _isShuttingDown;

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
            Dispatcher.BeginInvoke(new Action(() => _trayManager?.ShowAlertBalloon(alert.Title, alert.Message, alert.IsWarning)));
        };

        // 启动原生 ETW 内核网络流量监控
        _monitor = new EtwNetworkMonitor(
            (pid, isUpload, bytes) => _aggregator.RecordBytes(pid, isUpload, bytes),
            _settings.IgnoreLoopback);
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

        // 每秒定时结算实时速率并刷新托盘/界面，每 30 秒仅在有新流量写入时落盘
        _tickTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(1)
        };
        _tickTimer.Tick += OnTick;
        _tickTimer.Start();

        if (!startMinimized)
        {
            var win = GetOrCreateMainWindow();
            OnTick(this, EventArgs.Empty);
            win.ShowAndActivate();
        }
        else
        {
            OnTick(this, EventArgs.Empty);
        }
    }

    private MainWindow GetOrCreateMainWindow()
    {
        if (_mainWindow != null)
            return _mainWindow;

        _mainWindow = new MainWindow(
            _settings!,
            _storage!,
            _aggregator!,
            _monitor!,
            _iconService!,
            _autoStartEnabled);
        _mainWindow.AutoStartToggled += HandleAutoStartToggle;
        _mainWindow.OpenSettingsRequested += OpenSettingsDialog;
        _mainWindow.RestartAsAdminRequested += HandleRestartAsAdmin;
        return _mainWindow;
    }

    private void OnTick(object? sender, EventArgs e)
    {
        if (_aggregator == null || _settings == null || _monitor == null || _storage == null)
            return;

        bool windowVisible = _mainWindow != null && _mainWindow.IsVisible;
        var snapshot = _aggregator.Tick(_settings, includeItemList: windowVisible);

        _trayManager?.UpdateSpeedTooltip(
            snapshot.TotalUploadSpeedBps,
            snapshot.TotalDownloadSpeedBps,
            _monitor.State == MonitorState.Running);

        if (windowVisible)
        {
            _mainWindow!.ApplyLiveSnapshot(snapshot);
        }

        _saveCountdownSeconds--;
        if (_saveCountdownSeconds <= 0)
        {
            _saveCountdownSeconds = 30;
            // 仅当距上次保存后有新流量变化时才落盘，避免电脑空闲时反复写入 SSD
            if (_aggregator.IsDirty)
            {
                var fileToSave = _aggregator.CreateTodaySnapshotForSave();
                Task.Run(() => _storage.SaveDaily(fileToSave));
            }
        }
    }

    private void ToggleMainWindow()
    {
        if (_mainWindow != null && _mainWindow.IsVisible && _mainWindow.WindowState != WindowState.Minimized)
        {
            _mainWindow.Hide();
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
            _storage.SaveSettings(_settings);
            _mainWindow?.SetFooterHint("设置已保存并立即生效");
        }
    }

    private void HandleAutoStartToggle(bool enable)
    {
        var (success, message) = AutoStartService.SetAutoStart(enable);
        bool actualState = AutoStartService.IsAutoStartEnabled();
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
    }

    private void HandleRestartAsAdmin()
    {
        // 先保存今日数据、暂停监控并释放单实例互斥锁，让提权后的新实例可顺利接管
        _tickTimer?.Stop();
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
            _tickTimer?.Start();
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

        _tickTimer?.Stop();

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
