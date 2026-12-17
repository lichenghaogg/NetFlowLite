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
    private const double MaxShareBarWidth = 96.0;

    private static readonly SolidColorBrush ActiveNameBrush = CreateFrozenBrush(241, 245, 249);
    private static readonly SolidColorBrush IdleNameBrush = CreateFrozenBrush(184, 196, 214);
    private static readonly SolidColorBrush ActiveUpBrush = CreateFrozenBrush(251, 191, 36);
    private static readonly SolidColorBrush ActiveDownBrush = CreateFrozenBrush(56, 189, 248);
    private static readonly SolidColorBrush ZeroSpeedBrush = CreateFrozenBrush(78, 90, 110);

    public TrafficRowViewModel(TrafficDisplayItem source, ImageSource icon, double trafficShareRatio)
    {
        Source = source;
        Icon = icon;
        double clamped = Math.Max(0.0, Math.Min(1.0, trafficShareRatio));
        ShareBarWidth = source.PeriodTotalBytes > 0 ? Math.Max(4.0, Math.Round(clamped * MaxShareBarWidth, 1)) : 0.0;
    }

    public TrafficDisplayItem Source { get; }
    public ImageSource Icon { get; }
    public double ShareBarWidth { get; }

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

    public Visibility ActiveDotVisibility => Source.IsActiveNow ? Visibility.Visible : Visibility.Collapsed;
    public FontWeight UploadSpeedWeight => Source.UploadSpeedBps > 0 ? FontWeights.SemiBold : FontWeights.Normal;
    public FontWeight DownloadSpeedWeight => Source.DownloadSpeedBps > 0 ? FontWeights.SemiBold : FontWeights.Normal;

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
    private const int SparklineCapacity = 45;

    private readonly AppSettings _settings;
    private readonly StorageService _storage;
    private readonly TrafficAggregator _aggregator;
    private readonly EtwNetworkMonitor _monitor;
    private readonly IconService _iconService;

    private readonly ObservableCollection<TrafficRowViewModel> _rows = new();
    private readonly Queue<long> _upSpeedHistory = new(SparklineCapacity);
    private readonly Queue<long> _downSpeedHistory = new(SparklineCapacity);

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

        Icon = _iconService.AppWindowIcon;
        LstTraffic.ItemsSource = _rows;

        for (int i = 0; i < SparklineCapacity; i++)
        {
            _upSpeedHistory.Enqueue(0);
            _downSpeedHistory.Enqueue(0);
        }

        SourceInitialized += (_, _) => EnableDarkTitleBar();
        Loaded += (_, _) =>
        {
            AdjustAppNameColumnWidth();
            UpdateColumnHeaderSortIndicators();
            RenderSparklines();
        };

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
        if (DwmSetWindowAttribute(hwnd, 20, ref dark, sizeof(int)) != 0)
        {
            // 兼容较早期 Windows 10 版本
            DwmSetWindowAttribute(hwnd, 19, ref dark, sizeof(int));
        }
    }

    public void UpdateMonitorBanner()
    {
        if (_monitor.State == MonitorState.Running)
        {
            BannerAdminWarning.Visibility = Visibility.Collapsed;
            StatusDot.Fill = new SolidColorBrush(System.Windows.Media.Color.FromRgb(34, 197, 94));
            StatusPillBorder.Background = new SolidColorBrush(System.Windows.Media.Color.FromArgb(29, 34, 197, 94));
            StatusPillBorder.BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromArgb(65, 34, 197, 94));
            TxtMonitorStatus.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(134, 239, 172));
            TxtMonitorStatus.Text = "实时内核监控中";
        }
        else if (_monitor.State == MonitorState.RequiresAdmin)
        {
            BannerAdminWarning.Visibility = Visibility.Visible;
            TxtAdminWarning.Text = "当前未以管理员权限运行，无法读取系统内核网络流量。请点击右侧按钮提权，开启开机自启后以后每次登录将免弹 UAC 自动静默运行。";
            StatusDot.Fill = new SolidColorBrush(System.Windows.Media.Color.FromRgb(245, 158, 11));
            StatusPillBorder.Background = new SolidColorBrush(System.Windows.Media.Color.FromArgb(35, 245, 158, 11));
            StatusPillBorder.BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromArgb(80, 245, 158, 11));
            TxtMonitorStatus.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(253, 230, 138));
            TxtMonitorStatus.Text = "需要管理员权限";
        }
        else
        {
            BannerAdminWarning.Visibility = Visibility.Visible;
            TxtAdminWarning.Text = _monitor.StatusMessage;
            StatusDot.Fill = new SolidColorBrush(System.Windows.Media.Color.FromRgb(239, 68, 68));
            StatusPillBorder.Background = new SolidColorBrush(System.Windows.Media.Color.FromArgb(35, 239, 68, 68));
            StatusPillBorder.BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromArgb(80, 239, 68, 68));
            TxtMonitorStatus.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(252, 165, 165));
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

        // 即使主窗口隐藏也持续记录近 45 秒速率曲线，展开瞬间立刻呈现完整波形
        EnqueueHistory(_upSpeedHistory, snapshot.TotalUploadSpeedBps);
        EnqueueHistory(_downSpeedHistory, snapshot.TotalDownloadSpeedBps);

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

        AdjustAppNameColumnWidth();
    }

    public void OpenSettingsDialog()
    {
        var dlg = new AlertSettingsWindow(_settings, _iconService.AppWindowIcon)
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

        UpdateRatioBar(snapshot.TodayTotalUploadBytes, snapshot.TodayTotalDownloadBytes);
        RenderSparklines();

        bool speedColumnsHidden = ColUploadSpeed.Width == 0;
        ColUploadSpeed.Width = 116;
        ColDownloadSpeed.Width = 116;
        if (speedColumnsHidden)
            AdjustAppNameColumnWidth();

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

        UpdateRatioBar(totalUp, totalDown);
        ClearSparklines();

        ColUploadSpeed.Width = 0;
        ColDownloadSpeed.Width = 0;
        AdjustAppNameColumnWidth();

        ChkMergeSameApp.IsEnabled = false;
        BtnResetToday.IsEnabled = false;

        BindItemsToList(FilterAndSort(historyItems, isLive: false));
    }

    private void UpdateRatioBar(long upBytes, long downBytes)
    {
        long total = upBytes + downBytes;
        if (total <= 0)
        {
            BarUpRatio.Width = new GridLength(1, GridUnitType.Star);
            BarDownRatio.Width = new GridLength(1, GridUnitType.Star);
            return;
        }

        double upPct = Math.Max(0.03, (double)upBytes / total);
        double downPct = Math.Max(0.03, (double)downBytes / total);
        BarUpRatio.Width = new GridLength(upPct, GridUnitType.Star);
        BarDownRatio.Width = new GridLength(downPct, GridUnitType.Star);
    }

    private static void EnqueueHistory(Queue<long> queue, long value)
    {
        while (queue.Count >= SparklineCapacity)
            queue.Dequeue();
        queue.Enqueue(Math.Max(0, value));
    }

    private void RenderSparklines()
    {
        RenderSingleSparkline(_upSpeedHistory, CanvasUpSparkline, PolyUpLine, PolyUpArea);
        RenderSingleSparkline(_downSpeedHistory, CanvasDownSparkline, PolyDownLine, PolyDownArea);
    }

    private void ClearSparklines()
    {
        PolyUpLine.Points.Clear();
        PolyUpArea.Points.Clear();
        PolyDownLine.Points.Clear();
        PolyDownArea.Points.Clear();
    }

    private static void RenderSingleSparkline(
        Queue<long> values,
        Canvas canvas,
        System.Windows.Shapes.Polyline line,
        System.Windows.Shapes.Polygon area)
    {
        double width = canvas.Width;
        double height = canvas.Height;
        if (width <= 0 || height <= 0 || values.Count < 2)
            return;

        long maxVal = 1024; // 最低标尺 1 KB/s，避免极小波动占满高度
        foreach (long v in values)
        {
            if (v > maxVal)
                maxVal = v;
        }

        double topPad = 4.0;
        double bottomPad = 2.0;
        double usableHeight = Math.Max(4.0, height - topPad - bottomPad);
        double stepX = width / (values.Count - 1);

        var linePoints = new PointCollection(values.Count);
        var areaPoints = new PointCollection(values.Count + 2);
        areaPoints.Add(new System.Windows.Point(0, height));

        int idx = 0;
        foreach (long v in values)
        {
            double x = idx * stepX;
            double ratio = (double)v / maxVal;
            double y = height - bottomPad - (ratio * usableHeight);
            var pt = new System.Windows.Point(x, y);
            linePoints.Add(pt);
            areaPoints.Add(pt);
            idx++;
        }

        areaPoints.Add(new System.Windows.Point(width, height));

        line.Points = linePoints;
        area.Points = areaPoints;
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

        long maxTotalBytes = 0;
        foreach (var item in items)
        {
            if (item.PeriodTotalBytes > maxTotalBytes)
                maxTotalBytes = item.PeriodTotalBytes;
        }

        _rows.Clear();
        TrafficRowViewModel? reselect = null;
        foreach (var item in items)
        {
            double share = maxTotalBytes > 0 ? (double)item.PeriodTotalBytes / maxTotalBytes : 0.0;
            var vm = new TrafficRowViewModel(item, _iconService.GetIcon(item.ExecutablePath), share);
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

        UpdateEmptyState();
    }

    private void UpdateEmptyState()
    {
        if (_rows.Count > 0)
        {
            EmptyStatePanel.Visibility = Visibility.Collapsed;
            return;
        }

        EmptyStatePanel.Visibility = Visibility.Visible;
        if (!string.IsNullOrWhiteSpace(TxtSearch.Text))
        {
            TxtEmptyTitle.Text = $"未找到匹配“{TxtSearch.Text.Trim()}”的软件";
            TxtEmptySubTitle.Text = "尝试更换关键词，或点击搜索框右侧 × 清空过滤";
        }
        else if (!_isViewingToday)
        {
            TxtEmptyTitle.Text = $"{_selectedDate} 暂无记录";
            TxtEmptySubTitle.Text = "该日期未记录到任何软件流量";
        }
        else if (_monitor.State == MonitorState.RequiresAdmin)
        {
            TxtEmptyTitle.Text = "等待管理员权限以开启内核流量监控";
            TxtEmptySubTitle.Text = "点击顶部“以管理员身份重启”即可立即开始统计";
        }
        else
        {
            TxtEmptyTitle.Text = "暂无活跃软件流量";
            TxtEmptySubTitle.Text = "当软件产生网络通信时，会立即实时显示在这里";
        }
    }

    private void AdjustAppNameColumnWidth()
    {
        if (LstTraffic.ActualWidth <= 0)
            return;

        // 预留垂直细滚动条（9px）与左右安全边距，避免出现多余的横向滚动条
        double fixedCols = ColPid.Width + ColUploadSpeed.Width + ColDownloadSpeed.Width +
                           ColTotalUp.Width + ColTotalDown.Width + ColGrandTotal.Width;
        double availableForName = LstTraffic.ActualWidth - fixedCols - 30;
        ColAppName.Width = Math.Max(220, Math.Floor(availableForName));
    }

    private void UpdateColumnHeaderSortIndicators()
    {
        SetHeaderLabel(HdrName, "Name", "软件 / 进程");
        SetHeaderLabel(HdrPid, "Pid", "PID");
        SetHeaderLabel(HdrUpSpeed, "UpSpeed", "实时上行");
        SetHeaderLabel(HdrDownSpeed, "DownSpeed", "实时下行");
        SetHeaderLabel(HdrTotalUp, "TotalUp", "累计上行");
        SetHeaderLabel(HdrTotalDown, "TotalDown", "累计下行");
        SetHeaderLabel(HdrGrandTotal, "GrandTotal", "累计总计");
    }

    private void SetHeaderLabel(GridViewColumnHeader header, string colTag, string baseTitle)
    {
        if (string.Equals(_sortColumn, colTag, StringComparison.Ordinal))
        {
            header.Content = _sortDescending ? $"{baseTitle} ▼" : $"{baseTitle} ▲";
            header.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(56, 189, 248));
        }
        else
        {
            header.Content = baseTitle;
            header.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(136, 150, 174));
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

    private void OnListSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.WidthChanged)
        {
            AdjustAppNameColumnWidth();
        }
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
        bool empty = string.IsNullOrEmpty(TxtSearch.Text);
        TxtSearchPlaceholder.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        BtnClearSearch.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;

        if (_isViewingToday && _latestSnapshot != null)
            RenderTodayView(_latestSnapshot);
        else
            RenderHistoryView();
    }

    private void OnClearSearchClick(object sender, RoutedEventArgs e)
    {
        TxtSearch.Clear();
        TxtSearch.Focus();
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

        UpdateColumnHeaderSortIndicators();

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
