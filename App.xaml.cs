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

        // 初始化核心服务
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
            () => _settings.IgnoreLoopback);
        _monitor.Start();

        // 初始化主窗口（默认可隐藏驻留托盘）
        _mainWindow = new MainWindow(_settings, _storage, _aggregator, _monitor, _iconService);
        _mainWindow.AutoStartChanged += enabled => _trayManager?.SyncAutoStartChecked(enabled);
        _mainWindow.RestartAsAdminRequested += HandleRestartAsAdmin;

        // 初始化系统托盘
        _trayManager = new TrayIconManager();
        _trayManager.SyncAutoStartChecked(AutoStartService.IsAutoStartEnabled());
        _trayManager.ToggleMainWindowRequested += ToggleMainWindow;
        _trayManager.OpenSettingsRequested += () => _mainWindow.OpenSettingsDialog();
        _trayManager.ExportCsvRequested += () => _mainWindow.ExportCurrentViewCsv();
        _trayManager.AutoStartToggled += enabled => _mainWindow.SetAutoStartFromExternal(enabled);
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

        // 监听系统关机/注销，确保退出前保存当日统计
        SessionEnding += (_, _) => PersistAndCleanup();

        // 每秒定时结算实时速率并刷新托盘/界面，每 30 秒自动落盘今日数据
        _tickTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(1)
        };
        _tickTimer.Tick += OnTick;
        _tickTimer.Start();

        // 立即做一次首帧刷新
        OnTick(this, EventArgs.Empty);

        if (!startMinimized)
        {
            _mainWindow.ShowAndActivate();
        }
    }

    private void OnTick(object? sender, EventArgs e)
    {
        if (_aggregator == null || _settings == null || _monitor == null || _storage == null)
            return;

        var snapshot = _aggregator.Tick(_settings);
        _trayManager?.UpdateSpeedTooltip(
            snapshot.TotalUploadSpeedBps,
            snapshot.TotalDownloadSpeedBps,
            _monitor.State == MonitorState.Running);

        _mainWindow?.ApplyLiveSnapshot(snapshot);

        _saveCountdownSeconds--;
        if (_saveCountdownSeconds <= 0)
        {
            _saveCountdownSeconds = 30;
            var fileToSave = _aggregator.CreateTodaySnapshotForSave();
            Task.Run(() => _storage.SaveDaily(fileToSave));
        }
    }

    private void ToggleMainWindow()
    {
        if (_mainWindow == null)
            return;

        if (_mainWindow.IsVisible && _mainWindow.WindowState != WindowState.Minimized)
        {
            _mainWindow.Hide();
        }
        else
        {
            _mainWindow.ShowAndActivate();
        }
    }

    private void HandleRestartAsAdmin()
    {
        // 先保存今日数据、暂停监控并释放单实例互斥锁，让提权后的新实例可顺利接管
        _tickTimer?.Stop();
        if (_aggregator != null && _storage != null)
        {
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
            _mainWindow?.UpdateMonitorBanner();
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
        var token = _activateListenerCts.Token;

        Task.Run(() =>
        {
            while (!token.IsCancellationRequested)
            {
                if (_activateEvent.WaitOne(500))
                {
                    Dispatcher.BeginInvoke(new Action(() => _mainWindow?.ShowAndActivate()));
                }
            }
        }, token);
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
