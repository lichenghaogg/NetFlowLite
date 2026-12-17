using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using NetFlowLite.Core;
using NetFlowLite.Models;
using NetFlowLite.Services;

namespace NetFlowLite.UI;

public sealed class TrafficRowViewModel
{
    private static readonly SolidColorBrush ActiveNameBrush = CreateFrozenBrush(241, 245, 249);
    private static readonly SolidColorBrush IdleNameBrush = CreateFrozenBrush(180, 190, 206);
    private static readonly SolidColorBrush ActiveUpBrush = CreateFrozenBrush(245, 158, 11);
    private static readonly SolidColorBrush ActiveDownBrush = CreateFrozenBrush(56, 189, 248);
    private static readonly SolidColorBrush ZeroSpeedBrush = CreateFrozenBrush(88, 99, 118);

    public TrafficRowViewModel(TrafficDisplayItem source, ImageSource icon)
    {
        Source = source;
        Icon = icon;
    }

    public TrafficDisplayItem Source { get; }
    public ImageSource Icon { get; }
    public string DisplayName => Source.DisplayName;
    public string SubTitle => string.Equals(Source.DisplayName, Source.ProcessName, StringComparison.OrdinalIgnoreCase)
        ? (string.IsNullOrEmpty(Source.ExecutablePath) ? "系统进程" : Path.GetFileName(Source.ExecutablePath))
        : Source.ProcessName;
    public string TooltipPath => string.IsNullOrWhiteSpace(Source.ExecutablePath)
        ? $"{Source.DisplayName} ({Source.ProcessName})"
        : Source.ExecutablePath;
    public string PidLabel => Source.PidLabel;
    public string UploadSpeedText => Source.UploadSpeedBps > 0 ? ByteFormatter.FormatSpeed(Source.UploadSpeedBps) : "—";
    public string DownloadSpeedText => Source.DownloadSpeedBps > 0 ? ByteFormatter.FormatSpeed(Source.DownloadSpeedBps) : "—";
    public string PeriodUploadText => ByteFormatter.FormatBytes(Source.PeriodUploadBytes);
    public string PeriodDownloadText => ByteFormatter.FormatBytes(Source.PeriodDownloadBytes);
    public string PeriodTotalText => ByteFormatter.FormatBytes(Source.PeriodTotalBytes);

    public System.Windows.Media.Brush NameBrush => Source.IsActiveNow ? ActiveNameBrush : IdleNameBrush;
    public System.Windows.Media.Brush UploadSpeedBrush => Source.UploadSpeedBps > 0 ? ActiveUpBrush : ZeroSpeedBrush;
    public System.Windows.Media.Brush DownloadSpeedBrush => Source.DownloadSpeedBps > 0 ? ActiveDownBrush : ZeroSpeedBrush;

    private static SolidColorBrush CreateFrozenBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }
}

public sealed record DateOption(string DateValue, string Label, bool IsToday)
{
    public override string ToString() => Label;
}

public partial class MainWindow : Window
{
    private readonly AppSettings _settings;
    private readonly StorageService _storage;
    private readonly TrafficAggregator _aggregator;
    private readonly EtwNetworkMonitor _monitor;
    private readonly IconService _iconService;

    private readonly ObservableCollection<TrafficRowViewModel> _rows = new();

    private LiveTrafficSnapshot? _latestSnapshot;
    private DailyTrafficFile? _selectedHistoryFile;
    private string _selectedDate;
    private bool _isViewingToday = true;
    private bool _suppressUiEvents;

    private string _sortColumn = "Default";
    private bool _sortDescending = true;

    public bool AllowRealClose { get; set; }

    public event Action<bool>? AutoStartChanged;
    public event Action? RestartAsAdminRequested;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    public MainWindow(
        AppSettings settings,
        StorageService storage,
        TrafficAggregator aggregator,
        EtwNetworkMonitor monitor,
        IconService iconService)
    {
        InitializeComponent();

        _settings = settings;
        _storage = storage;
        _aggregator = aggregator;
        _monitor = monitor;
        _iconService = iconService;
        _selectedDate = aggregator.CurrentDate;

        LstTraffic.ItemsSource = _rows;

        SourceInitialized += (_, _) => EnableDarkTitleBar();

        _suppressUiEvents = true;
        ChkHideZero.IsChecked = _settings.HideZeroTraffic;
        ChkMergeSameApp.IsChecked = _settings.MergeSameAppProcesses;
        _suppressUiEvents = false;

        RefreshDateSelector();
        SyncAutoStartUi(AutoStartService.IsAutoStartEnabled());
        UpdateMonitorBanner();
    }

    private void EnableDarkTitleBar()
    {
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        int dark = 1;
        DwmSetWindowAttribute(hwnd, 20, ref dark, sizeof(int));
    }

    public void UpdateMonitorBanner()
    {
        if (_monitor.State == MonitorState.Running)
        {
            BannerAdminWarning.Visibility = Visibility.Collapsed;
            StatusDot.Fill = new SolidColorBrush(System.Windows.Media.Color.FromRgb(34, 197, 94));
            TxtMonitorStatus.Text = "实时内核监控中";
        }
        else if (_monitor.State == MonitorState.RequiresAdmin)
        {
            BannerAdminWarning.Visibility = Visibility.Visible;
            TxtAdminWarning.Text = "当前未以管理员权限运行，无法读取系统内核网络流量。请点击右侧按钮提权，开启开机自启后以后每次登录将免弹 UAC 自动静默运行。";
            StatusDot.Fill = new SolidColorBrush(System.Windows.Media.Color.FromRgb(245, 158, 11));
            TxtMonitorStatus.Text = "需要管理员权限";
        }
        else
        {
            BannerAdminWarning.Visibility = Visibility.Visible;
            TxtAdminWarning.Text = _monitor.StatusMessage;
            StatusDot.Fill = new SolidColorBrush(System.Windows.Media.Color.FromRgb(239, 68, 68));
            TxtMonitorStatus.Text = "监控未运行";
        }
    }

    public void SyncAutoStartUi(bool enabled)
    {
        _suppressUiEvents = true;
        ChkAutoStart.IsChecked = enabled;
        _suppressUiEvents = false;
    }

    public void RefreshDateSelector()
    {
        string today = _aggregator.CurrentDate;
        var dates = _storage.GetAvailableDates(today);

        _suppressUiEvents = true;
        CmbDateSelector.Items.Clear();

        DateOption? toSelect = null;
        foreach (string date in dates)
        {
            bool isToday = string.Equals(date, today, StringComparison.Ordinal);
            var option = new DateOption(date, isToday ? $"今天 ({date})" : date, isToday);
            CmbDateSelector.Items.Add(option);
            if (string.Equals(date, _selectedDate, StringComparison.Ordinal))
            {
                toSelect = option;
            }
        }

        if (toSelect == null && CmbDateSelector.Items.Count > 0)
        {
            toSelect = (DateOption)CmbDateSelector.Items[0]!;
            _selectedDate = toSelect.DateValue;
            _isViewingToday = toSelect.IsToday;
        }

        CmbDateSelector.SelectedItem = toSelect;
        _suppressUiEvents = false;
    }

    public void ApplyLiveSnapshot(LiveTrafficSnapshot snapshot)
    {
        bool dateRolled = !string.Equals(_latestSnapshot?.CurrentDate, snapshot.CurrentDate, StringComparison.Ordinal) &&
                          _latestSnapshot != null;
        _latestSnapshot = snapshot;

        if (dateRolled)
        {
            if (_isViewingToday)
                _selectedDate = snapshot.CurrentDate;
            RefreshDateSelector();
        }

        UpdateMonitorBanner();

        // 若窗口当前隐藏，不必消耗 CPU 重建 ListView 行，仅等展开时立刻渲染
        if (!IsVisible)
            return;

        if (_isViewingToday)
        {
            RenderTodayView(snapshot);
        }
    }

    public void ShowAndActivate()
    {
        if (!IsVisible)
            Show();

        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;

        Activate();
        Topmost = true;
        Topmost = false;
        Focus();

        if (_isViewingToday && _latestSnapshot != null)
        {
            RenderTodayView(_latestSnapshot);
        }
        else if (!_isViewingToday)
        {
            RenderHistoryView();
        }
    }

    public void OpenSettingsDialog()
    {
        var dlg = new AlertSettingsWindow(_settings)
        {
            Owner = IsVisible ? this : null
        };

        if (dlg.ShowDialog() == true)
        {
            _storage.SaveSettings(_settings);
            TxtFooterHint.Text = "设置已保存并立即生效";
        }
    }

    public void ExportCurrentViewCsv()
    {
        var items = GetCurrentFilteredItems();
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = "导出流量统计为 CSV",
            Filter = "CSV 表格文件 (*.csv)|*.csv",
            FileName = $"NetFlowLite_{_selectedDate}.csv"
        };

        if (dialog.ShowDialog(IsVisible ? this : null) == true)
        {
            try
            {
                _storage.ExportCsv(dialog.FileName, _selectedDate, items, _isViewingToday);
                TxtFooterHint.Text = $"已导出至 {Path.GetFileName(dialog.FileName)}";
            }
            catch (Exception ex)
            {
                System.Windows.MessageBox.Show(
                    this,
                    $"导出 CSV 失败：{ex.Message}",
                    "导出失败",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
        }
    }

    public void SetAutoStartFromExternal(bool enable)
    {
        var (success, message) = AutoStartService.SetAutoStart(enable);
        bool actualState = AutoStartService.IsAutoStartEnabled();
        SyncAutoStartUi(actualState);
        AutoStartChanged?.Invoke(actualState);
        TxtFooterHint.Text = message;

        if (!success && IsVisible)
        {
            System.Windows.MessageBox.Show(this, message, "开机自启设置", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    private void RenderTodayView(LiveTrafficSnapshot snapshot)
    {
        TxtTotalUpSpeed.Text = ByteFormatter.FormatSpeed(snapshot.TotalUploadSpeedBps);
        TxtTotalDownSpeed.Text = ByteFormatter.FormatSpeed(snapshot.TotalDownloadSpeedBps);
        TxtPeriodTotalUp.Text = $"今日累计 {ByteFormatter.FormatBytes(snapshot.TodayTotalUploadBytes)}";
        TxtPeriodTotalDown.Text = $"今日累计 {ByteFormatter.FormatBytes(snapshot.TodayTotalDownloadBytes)}";
        TxtPeriodGrandTotal.Text = ByteFormatter.FormatBytes(snapshot.TodayTotalUploadBytes + snapshot.TodayTotalDownloadBytes);
        TxtActiveSummary.Text = $"当前活跃 {snapshot.ActiveProcessCount} 个进程 · 共 {snapshot.Items.Count} 条记录";

        ColUploadSpeed.Width = 116;
        ColDownloadSpeed.Width = 116;
        ChkMergeSameApp.IsEnabled = true;
        BtnResetToday.IsEnabled = true;

        BindItemsToList(FilterAndSort(snapshot.Items, isLive: true));
    }

    private void RenderHistoryView()
    {
        _selectedHistoryFile = _storage.LoadDaily(_selectedDate);
        var historyItems = new List<TrafficDisplayItem>();
        long totalUp = 0;
        long totalDown = 0;

        if (_selectedHistoryFile != null)
        {
            foreach (var app in _selectedHistoryFile.Apps.Values)
            {
                totalUp += app.UploadBytes;
                totalDown += app.DownloadBytes;
                historyItems.Add(new TrafficDisplayItem
                {
                    RowKey = $"hist:{app.AppKey}",
                    AppKey = app.AppKey,
                    Pid = null,
                    PidLabel = "历史",
                    ProcessName = app.ProcessName,
                    DisplayName = app.DisplayName,
                    ExecutablePath = app.ExecutablePath,
                    UploadSpeedBps = 0,
                    DownloadSpeedBps = 0,
                    PeriodUploadBytes = app.UploadBytes,
                    PeriodDownloadBytes = app.DownloadBytes
                });
            }
        }

        TxtTotalUpSpeed.Text = "—";
        TxtTotalDownSpeed.Text = "—";
        TxtPeriodTotalUp.Text = $"{_selectedDate} 上行 {ByteFormatter.FormatBytes(totalUp)}";
        TxtPeriodTotalDown.Text = $"{_selectedDate} 下行 {ByteFormatter.FormatBytes(totalDown)}";
        TxtPeriodGrandTotal.Text = ByteFormatter.FormatBytes(totalUp + totalDown);
        TxtActiveSummary.Text = $"历史日期 · 共 {historyItems.Count} 个软件产生流量";

        ColUploadSpeed.Width = 0;
        ColDownloadSpeed.Width = 0;
        ChkMergeSameApp.IsEnabled = false;
        BtnResetToday.IsEnabled = false;

        BindItemsToList(FilterAndSort(historyItems, isLive: false));
    }

    private List<TrafficDisplayItem> GetCurrentFilteredItems()
    {
        if (_isViewingToday && _latestSnapshot != null)
            return FilterAndSort(_latestSnapshot.Items, isLive: true);

        var historyItems = new List<TrafficDisplayItem>();
        var file = _selectedHistoryFile ?? _storage.LoadDaily(_selectedDate);
        if (file != null)
        {
            foreach (var app in file.Apps.Values)
            {
                historyItems.Add(new TrafficDisplayItem
                {
                    RowKey = $"hist:{app.AppKey}",
                    AppKey = app.AppKey,
                    Pid = null,
                    PidLabel = "历史",
                    ProcessName = app.ProcessName,
                    DisplayName = app.DisplayName,
                    ExecutablePath = app.ExecutablePath,
                    PeriodUploadBytes = app.UploadBytes,
                    PeriodDownloadBytes = app.DownloadBytes
                });
            }
        }

        return FilterAndSort(historyItems, isLive: false);
    }

    private List<TrafficDisplayItem> FilterAndSort(IEnumerable<TrafficDisplayItem> source, bool isLive)
    {
        string keyword = TxtSearch.Text.Trim();
        bool hideZero = _settings.HideZeroTraffic;

        IEnumerable<TrafficDisplayItem> query = source;

        if (hideZero)
        {
            query = isLive
                ? query.Where(x => x.TotalSpeedBps > 0 || x.PeriodTotalBytes > 0)
                : query.Where(x => x.PeriodTotalBytes > 0);
        }

        if (!string.IsNullOrEmpty(keyword))
        {
            query = query.Where(x =>
                ContainsIgnoreCase(x.DisplayName, keyword) ||
                ContainsIgnoreCase(x.ProcessName, keyword) ||
                ContainsIgnoreCase(x.ExecutablePath, keyword) ||
                ContainsIgnoreCase(x.PidLabel, keyword));
        }

        query = (_sortColumn, _sortDescending) switch
        {
            ("Name", true) => query.OrderByDescending(x => x.DisplayName, StringComparer.OrdinalIgnoreCase),
            ("Name", false) => query.OrderBy(x => x.DisplayName, StringComparer.OrdinalIgnoreCase),
            ("Pid", true) => query.OrderByDescending(x => x.Pid ?? -1),
            ("Pid", false) => query.OrderBy(x => x.Pid ?? int.MaxValue),
            ("UpSpeed", true) => query.OrderByDescending(x => x.UploadSpeedBps).ThenByDescending(x => x.PeriodUploadBytes),
            ("UpSpeed", false) => query.OrderBy(x => x.UploadSpeedBps).ThenBy(x => x.PeriodUploadBytes),
            ("DownSpeed", true) => query.OrderByDescending(x => x.DownloadSpeedBps).ThenByDescending(x => x.PeriodDownloadBytes),
            ("DownSpeed", false) => query.OrderBy(x => x.DownloadSpeedBps).ThenBy(x => x.PeriodDownloadBytes),
            ("TotalUp", true) => query.OrderByDescending(x => x.PeriodUploadBytes),
            ("TotalUp", false) => query.OrderBy(x => x.PeriodUploadBytes),
            ("TotalDown", true) => query.OrderByDescending(x => x.PeriodDownloadBytes),
            ("TotalDown", false) => query.OrderBy(x => x.PeriodDownloadBytes),
            ("GrandTotal", true) => query.OrderByDescending(x => x.PeriodTotalBytes),
            ("GrandTotal", false) => query.OrderBy(x => x.PeriodTotalBytes),
            _ => isLive
                ? query.OrderByDescending(x => x.TotalSpeedBps).ThenByDescending(x => x.PeriodTotalBytes)
                : query.OrderByDescending(x => x.PeriodTotalBytes)
        };

        return query.ToList();
    }

    private void BindItemsToList(List<TrafficDisplayItem> items)
    {
        string? selectedRowKey = (LstTraffic.SelectedItem as TrafficRowViewModel)?.Source.RowKey;

        _rows.Clear();
        TrafficRowViewModel? reselect = null;
        foreach (var item in items)
        {
            var vm = new TrafficRowViewModel(item, _iconService.GetIcon(item.ExecutablePath));
            _rows.Add(vm);
            if (selectedRowKey != null && string.Equals(item.RowKey, selectedRowKey, StringComparison.Ordinal))
            {
                reselect = vm;
            }
        }

        if (reselect != null)
        {
            LstTraffic.SelectedItem = reselect;
        }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!AllowRealClose)
        {
            e.Cancel = true;
            Hide();
            return;
        }

        base.OnClosing(e);
    }

    private void OnDateSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiEvents || CmbDateSelector.SelectedItem is not DateOption opt)
            return;

        _selectedDate = opt.DateValue;
        _isViewingToday = opt.IsToday;

        if (_isViewingToday && _latestSnapshot != null)
            RenderTodayView(_latestSnapshot);
        else
            RenderHistoryView();
    }

    private void OnSearchTextChanged(object sender, TextChangedEventArgs e)
    {
        TxtSearchPlaceholder.Visibility = string.IsNullOrEmpty(TxtSearch.Text)
            ? Visibility.Visible
            : Visibility.Collapsed;

        if (_isViewingToday && _latestSnapshot != null)
            RenderTodayView(_latestSnapshot);
        else
            RenderHistoryView();
    }

    private void OnFilterOptionChanged(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents)
            return;

        _settings.HideZeroTraffic = ChkHideZero.IsChecked == true;
        _settings.MergeSameAppProcesses = ChkMergeSameApp.IsChecked == true;
        _storage.SaveSettings(_settings);

        if (_isViewingToday && _latestSnapshot != null)
        {
            // 立即触发一次聚合刷新以响应合并模式切换
            var snapshot = _aggregator.Tick(_settings);
            _latestSnapshot = snapshot;
            RenderTodayView(snapshot);
        }
        else
        {
            RenderHistoryView();
        }
    }

    private void OnColumnHeaderClick(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is not GridViewColumnHeader header || header.Tag is not string colTag)
            return;

        if (string.Equals(_sortColumn, colTag, StringComparison.Ordinal))
        {
            _sortDescending = !_sortDescending;
        }
        else
        {
            _sortColumn = colTag;
            _sortDescending = true;
        }

        if (_isViewingToday && _latestSnapshot != null)
            RenderTodayView(_latestSnapshot);
        else
            RenderHistoryView();
    }

    private void OnAutoStartCheckClick(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents)
            return;

        bool target = ChkAutoStart.IsChecked == true;
        SetAutoStartFromExternal(target);
    }

    private void OnRestartAsAdminClick(object sender, RoutedEventArgs e)
    {
        RestartAsAdminRequested?.Invoke();
    }

    private void OnExportCsvClick(object sender, RoutedEventArgs e)
    {
        ExportCurrentViewCsv();
    }

    private void OnOpenSettingsClick(object sender, RoutedEventArgs e)
    {
        OpenSettingsDialog();
    }

    private void OnResetTodayClick(object sender, RoutedEventArgs e)
    {
        var result = System.Windows.MessageBox.Show(
            this,
            "确认清空今天的所有累计流量统计吗？此操作不可撤销。",
            "清空今日统计",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);

        if (result == MessageBoxResult.Yes)
        {
            _aggregator.ResetToday();
            _storage.SaveDaily(_aggregator.CreateTodaySnapshotForSave());
            var snapshot = _aggregator.Tick(_settings);
            _latestSnapshot = snapshot;
            RenderTodayView(snapshot);
            TxtFooterHint.Text = "已清空今日统计数据";
        }
    }

    private void OnOpenDataFolderClick(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = _storage.RootDirectory,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            TxtFooterHint.Text = $"打开目录失败：{ex.Message}";
        }
    }

    private void OnListDoubleClick(object sender, MouseButtonEventArgs e)
    {
        LocateSelectedExecutable();
    }

    private void OnLocateExecutableClick(object sender, RoutedEventArgs e)
    {
        LocateSelectedExecutable();
    }

    private void OnCopyPathClick(object sender, RoutedEventArgs e)
    {
        if (LstTraffic.SelectedItem is TrafficRowViewModel row && !string.IsNullOrWhiteSpace(row.Source.ExecutablePath))
        {
            System.Windows.Clipboard.SetText(row.Source.ExecutablePath);
            TxtFooterHint.Text = "已复制路径到剪贴板";
        }
    }

    private static bool ContainsIgnoreCase(string? text, string keyword)
    {
        return !string.IsNullOrEmpty(text) &&
               text!.IndexOf(keyword, StringComparison.OrdinalIgnoreCase) >= 0;
    }

    private void LocateSelectedExecutable()
    {
        if (LstTraffic.SelectedItem is not TrafficRowViewModel row)
            return;

        string path = row.Source.ExecutablePath;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            TxtFooterHint.Text = "该系统进程没有可直接定位的本地可执行文件";
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"/select,\"{path}\"",
                UseShellExecute = true
            });
        }
        catch
        {
            // 忽略资源管理器调用失败
        }
    }
}
