using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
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

public sealed class TrafficRowViewModel : INotifyPropertyChanged
{
    private const double MaxShareBarWidth = 96.0;

    private static readonly SolidColorBrush ActiveNameBrush = CreateFrozenBrush(241, 245, 249);
    private static readonly SolidColorBrush IdleNameBrush = CreateFrozenBrush(184, 196, 214);
    private static readonly SolidColorBrush ActiveUpBrush = CreateFrozenBrush(251, 191, 36);
    private static readonly SolidColorBrush ActiveDownBrush = CreateFrozenBrush(56, 189, 248);
    private static readonly SolidColorBrush ZeroSpeedBrush = CreateFrozenBrush(78, 90, 110);

    private TrafficDisplayItem _source;
    private double _shareBarWidth;

    public event PropertyChangedEventHandler? PropertyChanged;

    public TrafficRowViewModel(TrafficDisplayItem source, ImageSource icon, double trafficShareRatio)
    {
        _source = source;
        Icon = icon;
        _shareBarWidth = ComputeShareBarWidth(source.PeriodTotalBytes, trafficShareRatio);
    }

    public TrafficDisplayItem Source => _source;
    public ImageSource Icon { get; }
    public double ShareBarWidth => _shareBarWidth;

    public string DisplayName => _source.DisplayName;
    public string SubTitle => string.Equals(_source.DisplayName, _source.ProcessName, StringComparison.OrdinalIgnoreCase)
        ? (string.IsNullOrEmpty(_source.ExecutablePath) ? "系统进程" : Path.GetFileName(_source.ExecutablePath))
        : _source.ProcessName;
    public string TooltipPath => string.IsNullOrWhiteSpace(_source.ExecutablePath)
        ? $"{_source.DisplayName} ({_source.ProcessName})"
        : _source.ExecutablePath;
    public string PidLabel => _source.PidLabel;
    public string UploadSpeedText => _source.UploadSpeedBps > 0 ? ByteFormatter.FormatSpeed(_source.UploadSpeedBps) : "—";
    public string DownloadSpeedText => _source.DownloadSpeedBps > 0 ? ByteFormatter.FormatSpeed(_source.DownloadSpeedBps) : "—";
    public string PeriodUploadText => ByteFormatter.FormatBytes(_source.PeriodUploadBytes);
    public string PeriodDownloadText => ByteFormatter.FormatBytes(_source.PeriodDownloadBytes);
    public string PeriodTotalText => ByteFormatter.FormatBytes(_source.PeriodTotalBytes);

    public Visibility ActiveDotVisibility => _source.IsActiveNow ? Visibility.Visible : Visibility.Collapsed;
    public FontWeight UploadSpeedWeight => _source.UploadSpeedBps > 0 ? FontWeights.SemiBold : FontWeights.Normal;
    public FontWeight DownloadSpeedWeight => _source.DownloadSpeedBps > 0 ? FontWeights.SemiBold : FontWeights.Normal;

    public System.Windows.Media.Brush NameBrush => _source.IsActiveNow ? ActiveNameBrush : IdleNameBrush;
    public System.Windows.Media.Brush UploadSpeedBrush => _source.UploadSpeedBps > 0 ? ActiveUpBrush : ZeroSpeedBrush;
    public System.Windows.Media.Brush DownloadSpeedBrush => _source.DownloadSpeedBps > 0 ? ActiveDownBrush : ZeroSpeedBrush;

    /// <summary>
    /// 原地更新数据字段，仅在数值确实变化时通知界面，避免整表重建带来的闪烁与 GC 分配。
    /// </summary>
    public void Update(TrafficDisplayItem next, double trafficShareRatio)
    {
        var prev = _source;
        double nextShareWidth = ComputeShareBarWidth(next.PeriodTotalBytes, trafficShareRatio);

        bool changed =
            prev.UploadSpeedBps != next.UploadSpeedBps ||
            prev.DownloadSpeedBps != next.DownloadSpeedBps ||
            prev.PeriodUploadBytes != next.PeriodUploadBytes ||
            prev.PeriodDownloadBytes != next.PeriodDownloadBytes ||
            Math.Abs(_shareBarWidth - nextShareWidth) > 0.2 ||
            !string.Equals(prev.PidLabel, next.PidLabel, StringComparison.Ordinal) ||
            !string.Equals(prev.DisplayName, next.DisplayName, StringComparison.Ordinal);

        _source = next;
        _shareBarWidth = nextShareWidth;

        if (changed)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
        }
    }

    private static double ComputeShareBarWidth(long totalBytes, double ratio)
    {
        if (totalBytes <= 0)
            return 0.0;
        double clamped = Math.Max(0.0, Math.Min(1.0, ratio));
        return Math.Max(4.0, Math.Round(clamped * MaxShareBarWidth, 1));
    }

    private static SolidColorBrush CreateFrozenBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }
}

public enum DateRangeKind
{
    Today,
    Last7Days,
    Last30Days,
    SingleDay
}

public partial class MainWindow : Window
{
    private static readonly string[] ChineseMonths =
    {
        "一月", "二月", "三月", "四月", "五月", "六月",
        "七月", "八月", "九月", "十月", "十一月", "十二月"
    };

    // 静态冻结画刷，杜绝每秒刷新产生额外 Brush 堆分配
    private static readonly SolidColorBrush RunningDotBrush = CreateFrozenBrush(34, 197, 94);
    private static readonly SolidColorBrush RunningPillBg = CreateFrozenBrush(29, 34, 197, 94);
    private static readonly SolidColorBrush RunningPillBorder = CreateFrozenBrush(65, 34, 197, 94);
    private static readonly SolidColorBrush RunningPillText = CreateFrozenBrush(134, 239, 172);

    private static readonly SolidColorBrush WarnDotBrush = CreateFrozenBrush(245, 158, 11);
    private static readonly SolidColorBrush WarnPillBg = CreateFrozenBrush(35, 245, 158, 11);
    private static readonly SolidColorBrush WarnPillBorder = CreateFrozenBrush(80, 245, 158, 11);
    private static readonly SolidColorBrush WarnPillText = CreateFrozenBrush(253, 230, 138);

    private static readonly SolidColorBrush ErrorDotBrush = CreateFrozenBrush(239, 68, 68);
    private static readonly SolidColorBrush ErrorPillBg = CreateFrozenBrush(35, 239, 68, 68);
    private static readonly SolidColorBrush ErrorPillBorder = CreateFrozenBrush(80, 239, 68, 68);
    private static readonly SolidColorBrush ErrorPillText = CreateFrozenBrush(252, 165, 165);

    private static readonly SolidColorBrush HeaderActiveBrush = CreateFrozenBrush(56, 189, 248);
    private static readonly SolidColorBrush HeaderNormalBrush = CreateFrozenBrush(136, 150, 174);

    // 日历弹窗专用冻结画刷
    private static readonly SolidColorBrush CalSelectedBg = CreateFrozenBrush(0, 149, 255);
    private static readonly SolidColorBrush CalSelectedFg = CreateFrozenBrush(255, 255, 255);
    private static readonly SolidColorBrush CalRangeBg = CreateFrozenBrush(38, 0, 149, 255);
    private static readonly SolidColorBrush CalRangeBorder = CreateFrozenBrush(72, 0, 149, 255);
    private static readonly SolidColorBrush CalTodayBg = CreateFrozenBrush(34, 43, 62);
    private static readonly SolidColorBrush CalTodayBorder = CreateFrozenBrush(59, 82, 122);
    private static readonly SolidColorBrush CalNormalFg = CreateFrozenBrush(226, 232, 240);
    private static readonly SolidColorBrush CalDisabledFg = CreateFrozenBrush(70, 83, 106);
    private static readonly SolidColorBrush CalOutOfMonthFg = CreateFrozenBrush(45, 55, 75);
    private static readonly SolidColorBrush PresetActiveBg = CreateFrozenBrush(0, 149, 255);
    private static readonly SolidColorBrush PresetActiveBorder = CreateFrozenBrush(56, 189, 248);
    private static readonly SolidColorBrush PresetIdleBg = CreateFrozenBrush(28, 37, 56);
    private static readonly SolidColorBrush PresetIdleBorder = CreateFrozenBrush(40, 53, 78);
    private static readonly SolidColorBrush PresetIdleFg = CreateFrozenBrush(203, 213, 225);

    private readonly AppSettings _settings;
    private readonly StorageService _storage;
    private readonly TrafficAggregator _aggregator;
    private readonly EtwNetworkMonitor _monitor;
    private readonly IconService _iconService;

    private readonly ObservableCollection<TrafficRowViewModel> _rows = new();
    private readonly long[] _upSparkBuffer = new long[TrafficAggregator.SparklineCapacity];
    private readonly long[] _downSparkBuffer = new long[TrafficAggregator.SparklineCapacity];

    private LiveTrafficSnapshot? _latestSnapshot;
    private DateRangeKind _selectedKind = DateRangeKind.Today;
    private DateTime? _selectedSingleDate;
    private DateTime _calendarDisplayMonth = new(DateTime.Today.Year, DateTime.Today.Month, 1);
    private HashSet<string> _datesWithData = new(StringComparer.Ordinal);
    private List<TrafficDisplayItem> _cachedPeriodItems = new();
    private long _cachedPeriodTotalUp;
    private long _cachedPeriodTotalDown;
    private int _cachedPeriodDaysWithData;
    private bool _suppressUiEvents;

    private bool IsViewingToday => _selectedKind == DateRangeKind.Today;

    private MonitorState? _lastBannerState;
    private string? _lastBannerMessage;

    private string _sortColumn = "Default";
    private bool _sortDescending = true;

    public bool AllowRealClose { get; set; }

    public event Action<bool>? AutoStartToggled;
    public event Action? OpenSettingsRequested;
    public event Action? RestartAsAdminRequested;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    public MainWindow(
        AppSettings settings,
        StorageService storage,
        TrafficAggregator aggregator,
        EtwNetworkMonitor monitor,
        IconService iconService,
        bool initialAutoStartEnabled)
    {
        InitializeComponent();

        _settings = settings;
        _storage = storage;
        _aggregator = aggregator;
        _monitor = monitor;
        _iconService = iconService;

        Icon = _iconService.AppWindowIcon;
        LstTraffic.ItemsSource = _rows;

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
        ChkAutoStart.IsChecked = initialAutoStartEnabled;
        _suppressUiEvents = false;

        RefreshDateSelector();
        UpdateMonitorBanner(force: true);
    }

    private static SolidColorBrush CreateFrozenBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    private static SolidColorBrush CreateFrozenBrush(byte a, byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(System.Windows.Media.Color.FromArgb(a, r, g, b));
        brush.Freeze();
        return brush;
    }

    private void EnableDarkTitleBar()
    {
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        int dark = 1;
        if (DwmSetWindowAttribute(hwnd, 20, ref dark, sizeof(int)) != 0)
        {
            DwmSetWindowAttribute(hwnd, 19, ref dark, sizeof(int));
        }
    }

    public void SetFooterHint(string text)
    {
        TxtFooterHint.Text = text;
    }

    public void UpdateMonitorBanner(bool force = false)
    {
        var currentState = _monitor.State;
        string currentMessage = _monitor.StatusMessage;

        if (!force && _lastBannerState == currentState && string.Equals(_lastBannerMessage, currentMessage, StringComparison.Ordinal))
            return;

        _lastBannerState = currentState;
        _lastBannerMessage = currentMessage;

        if (currentState == MonitorState.Running)
        {
            BannerAdminWarning.Visibility = Visibility.Collapsed;
            StatusDot.Fill = RunningDotBrush;
            StatusPillBorder.Background = RunningPillBg;
            StatusPillBorder.BorderBrush = RunningPillBorder;
            TxtMonitorStatus.Foreground = RunningPillText;
            TxtMonitorStatus.Text = "实时内核监控中";
        }
        else if (currentState == MonitorState.RequiresAdmin)
        {
            BannerAdminWarning.Visibility = Visibility.Visible;
            TxtAdminWarning.Text = "当前未以管理员权限运行，无法读取系统内核网络流量。请点击右侧按钮提权，开启开机自启后以后每次登录将免弹 UAC 自动静默运行。";
            StatusDot.Fill = WarnDotBrush;
            StatusPillBorder.Background = WarnPillBg;
            StatusPillBorder.BorderBrush = WarnPillBorder;
            TxtMonitorStatus.Foreground = WarnPillText;
            TxtMonitorStatus.Text = "需要管理员权限";
        }
        else
        {
            BannerAdminWarning.Visibility = Visibility.Visible;
            TxtAdminWarning.Text = currentMessage;
            StatusDot.Fill = ErrorDotBrush;
            StatusPillBorder.Background = ErrorPillBg;
            StatusPillBorder.BorderBrush = ErrorPillBorder;
            TxtMonitorStatus.Foreground = ErrorPillText;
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
        DateTime today = ParseTodayDate(_aggregator.CurrentDate);
        DateTime oldestDay = today.AddDays(-29);
        _datesWithData = _storage.GetDatesWithData(oldestDay, today.AddDays(-1));

        // 若此前选中的单日已滑出近 30 天范围或无数据，自动回退今日
        if (_selectedKind == DateRangeKind.SingleDay)
        {
            if (!_selectedSingleDate.HasValue ||
                _selectedSingleDate.Value < oldestDay ||
                _selectedSingleDate.Value >= today ||
                !_datesWithData.Contains(_selectedSingleDate.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)))
            {
                _selectedKind = DateRangeKind.Today;
                _selectedSingleDate = null;
            }
        }

        UpdateSelectedDateTriggerLabel();

        if (PopupDatePicker.IsOpen)
        {
            RenderCalendarPopup();
        }
    }

    private void UpdateSelectedDateTriggerLabel()
    {
        DateTime today = ParseTodayDate(_aggregator.CurrentDate);
        string todayStr = today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        TxtSelectedDateLabel.Text = _selectedKind switch
        {
            DateRangeKind.Today => $"今日 ({todayStr})",
            DateRangeKind.Last7Days => "最近一周 (近 7 天)",
            DateRangeKind.Last30Days => "最近一个月 (近 30 天)",
            DateRangeKind.SingleDay when _selectedSingleDate.HasValue =>
                $"{_selectedSingleDate.Value:yyyy-MM-dd}  {GetChineseWeekday(_selectedSingleDate.Value.DayOfWeek)}",
            _ => $"今日 ({todayStr})"
        };
    }

    private void RenderCalendarPopup()
    {
        DateTime today = ParseTodayDate(_aggregator.CurrentDate);
        DateTime oldestDay = today.AddDays(-29);
        DateTime minMonth = new(oldestDay.Year, oldestDay.Month, 1);
        DateTime maxMonth = new(today.Year, today.Month, 1);

        if (_calendarDisplayMonth < minMonth)
            _calendarDisplayMonth = minMonth;
        if (_calendarDisplayMonth > maxMonth)
            _calendarDisplayMonth = maxMonth;

        // 1. 刷新顶部 3 个快捷周期按钮的高亮态
        ApplyPresetButtonStyle(BtnPresetToday, _selectedKind == DateRangeKind.Today);
        ApplyPresetButtonStyle(BtnPresetLast7, _selectedKind == DateRangeKind.Last7Days);
        ApplyPresetButtonStyle(BtnPresetLast30, _selectedKind == DateRangeKind.Last30Days);

        // 2. 刷新月份标题与翻页按钮状态（例如：十二月 2026）
        TxtCalendarMonthTitle.Text = $"{ChineseMonths[_calendarDisplayMonth.Month - 1]} {_calendarDisplayMonth.Year}";
        BtnPrevMonth.IsEnabled = _calendarDisplayMonth > minMonth;
        BtnNextMonth.IsEnabled = _calendarDisplayMonth < maxMonth;

        // 3. 按周一为每周第一天渲染 35 或 42 个日期格
        CalendarDaysGrid.Children.Clear();
        var dayStyle = (Style)FindResource("CalendarDayButtonStyle");

        int daysInMonth = DateTime.DaysInMonth(_calendarDisplayMonth.Year, _calendarDisplayMonth.Month);
        int leadingDays = ((int)_calendarDisplayMonth.DayOfWeek + 6) % 7; // Monday=0 ... Sunday=6
        int totalRows = (leadingDays + daysInMonth + 6) / 7;
        int totalCells = totalRows * 7;

        DateTime gridStart = _calendarDisplayMonth.AddDays(-leadingDays);
        DateTime last7Start = today.AddDays(-6);

        for (int i = 0; i < totalCells; i++)
        {
            DateTime cellDate = gridStart.AddDays(i);
            bool isCurrentMonth = cellDate.Month == _calendarDisplayMonth.Month && cellDate.Year == _calendarDisplayMonth.Year;

            var btn = new System.Windows.Controls.Button
            {
                Content = cellDate.Day.ToString(CultureInfo.InvariantCulture),
                Style = dayStyle
            };

            if (!isCurrentMonth)
            {
                // 相邻月份补位日期（如参考图中的 30 / 1 2 3）：淡灰不可选
                btn.IsEnabled = false;
                btn.Foreground = CalOutOfMonthFg;
                btn.Tag = "Disabled";
            }
            else
            {
                string dateStr = cellDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                bool isToday = cellDate == today;
                bool in30DayWindow = cellDate >= oldestDay && cellDate <= today;
                bool hasData = isToday || (in30DayWindow && _datesWithData.Contains(dateStr));

                bool isSelected = (isToday && _selectedKind == DateRangeKind.Today) ||
                                  (_selectedKind == DateRangeKind.SingleDay && _selectedSingleDate == cellDate);

                bool isInActiveRange =
                    (_selectedKind == DateRangeKind.Last7Days && cellDate >= last7Start && cellDate <= today && hasData) ||
                    (_selectedKind == DateRangeKind.Last30Days && in30DayWindow && hasData);

                if (isSelected)
                {
                    btn.Background = CalSelectedBg;
                    btn.Foreground = CalSelectedFg;
                    btn.FontWeight = FontWeights.Bold;
                    btn.Tag = "Selected";
                    btn.ToolTip = isToday ? $"{dateStr}（今日）" : $"{dateStr}（当前已选）";
                    DateTime captured = cellDate;
                    btn.Click += (_, _) => SelectCalendarDay(captured);
                }
                else if (!hasData)
                {
                    btn.IsEnabled = false;
                    btn.Foreground = CalDisabledFg;
                    btn.Tag = "Disabled";
                    btn.ToolTip = cellDate > today
                        ? $"{dateStr}（未来日期）"
                        : cellDate < oldestDay
                            ? $"{dateStr}（超出近 30 天范围）"
                            : $"{dateStr}（无流量数据）";
                }
                else if (isInActiveRange)
                {
                    btn.Background = CalRangeBg;
                    btn.BorderBrush = CalRangeBorder;
                    btn.Foreground = CalNormalFg;
                    btn.FontWeight = isToday ? FontWeights.SemiBold : FontWeights.Normal;
                    btn.Tag = "InRange";
                    btn.ToolTip = isToday ? $"{dateStr}（今日，点击切换单日）" : $"{dateStr}（有记录，点击查看当日）";
                    DateTime captured = cellDate;
                    btn.Click += (_, _) => SelectCalendarDay(captured);
                }
                else if (isToday)
                {
                    btn.Background = CalTodayBg;
                    btn.BorderBrush = CalTodayBorder;
                    btn.Foreground = CalNormalFg;
                    btn.FontWeight = FontWeights.SemiBold;
                    btn.Tag = "Normal";
                    btn.ToolTip = $"{dateStr}（今日）";
                    DateTime captured = cellDate;
                    btn.Click += (_, _) => SelectCalendarDay(captured);
                }
                else
                {
                    btn.Foreground = CalNormalFg;
                    btn.Tag = "Normal";
                    btn.ToolTip = $"{dateStr}（有记录，点击查看当日）";
                    DateTime captured = cellDate;
                    btn.Click += (_, _) => SelectCalendarDay(captured);
                }
            }

            CalendarDaysGrid.Children.Add(btn);
        }
    }

    private static void ApplyPresetButtonStyle(System.Windows.Controls.Button btn, bool active)
    {
        if (active)
        {
            btn.Background = PresetActiveBg;
            btn.BorderBrush = PresetActiveBorder;
            btn.Foreground = CalSelectedFg;
            btn.FontWeight = FontWeights.SemiBold;
        }
        else
        {
            btn.Background = PresetIdleBg;
            btn.BorderBrush = PresetIdleBorder;
            btn.Foreground = PresetIdleFg;
            btn.FontWeight = FontWeights.Normal;
        }
    }

    private void SelectDateRange(DateRangeKind kind, DateTime? singleDate = null)
    {
        _selectedKind = kind;
        _selectedSingleDate = kind == DateRangeKind.SingleDay ? singleDate?.Date : null;

        PopupDatePicker.IsOpen = false;
        UpdateSelectedDateTriggerLabel();

        if (IsViewingToday)
        {
            if (_latestSnapshot != null)
                RenderTodayView(_latestSnapshot);
        }
        else
        {
            ReloadSelectedPeriodData();
            RenderPeriodView();
        }
    }

    private void SelectCalendarDay(DateTime day)
    {
        DateTime today = ParseTodayDate(_aggregator.CurrentDate);
        if (day.Date == today)
        {
            SelectDateRange(DateRangeKind.Today);
        }
        else
        {
            SelectDateRange(DateRangeKind.SingleDay, day.Date);
        }
    }

    private static DateTime ParseTodayDate(string dateStr)
    {
        return DateTime.TryParseExact(dateStr, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt)
            ? dt.Date
            : DateTime.Today;
    }

    private static string GetChineseWeekday(DayOfWeek dayOfWeek)
    {
        return dayOfWeek switch
        {
            DayOfWeek.Monday => "周一",
            DayOfWeek.Tuesday => "周二",
            DayOfWeek.Wednesday => "周三",
            DayOfWeek.Thursday => "周四",
            DayOfWeek.Friday => "周五",
            DayOfWeek.Saturday => "周六",
            _ => "周日"
        };
    }

    public void ApplyLiveSnapshot(LiveTrafficSnapshot snapshot)
    {
        bool dateRolled = !string.Equals(_latestSnapshot?.CurrentDate, snapshot.CurrentDate, StringComparison.Ordinal) &&
                          _latestSnapshot != null;
        _latestSnapshot = snapshot;

        if (dateRolled)
        {
            RefreshDateSelector();
            if (!IsViewingToday)
                ReloadSelectedPeriodData();
        }

        if (!IsVisible)
            return;

        UpdateMonitorBanner();

        if (IsViewingToday)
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

        UpdateMonitorBanner();

        if (IsViewingToday && _latestSnapshot != null)
        {
            RenderTodayView(_latestSnapshot);
        }
        else if (!IsViewingToday)
        {
            ReloadSelectedPeriodData();
            RenderPeriodView();
        }

        AdjustAppNameColumnWidth();
    }

    public void ExportCurrentViewCsv()
    {
        var items = GetCurrentFilteredItems();
        var (periodLabel, fileSuffix) = GetCurrentExportLabels();
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = "导出流量统计为 CSV",
            Filter = "CSV 表格文件 (*.csv)|*.csv",
            FileName = $"NetFlowLite_{fileSuffix}.csv"
        };

        if (dialog.ShowDialog(IsVisible ? this : null) == true)
        {
            try
            {
                _storage.ExportCsv(dialog.FileName, periodLabel, items, IsViewingToday);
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

    private (string PeriodLabel, string FileSuffix) GetCurrentExportLabels()
    {
        DateTime today = ParseTodayDate(_aggregator.CurrentDate);
        string todayStr = today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        return _selectedKind switch
        {
            DateRangeKind.Today => (todayStr, todayStr),
            DateRangeKind.Last7Days => ($"{today.AddDays(-6):yyyy-MM-dd} ~ {todayStr}", $"最近一周_{todayStr}"),
            DateRangeKind.Last30Days => ($"{today.AddDays(-29):yyyy-MM-dd} ~ {todayStr}", $"最近一个月_{todayStr}"),
            DateRangeKind.SingleDay when _selectedSingleDate.HasValue => (
                _selectedSingleDate.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                _selectedSingleDate.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
            _ => (todayStr, todayStr)
        };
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

        BindItemsToList(FilterAndSort(snapshot.Items, isLive: true));
    }

    private void ReloadSelectedPeriodData()
    {
        DateTime today = ParseTodayDate(_aggregator.CurrentDate);
        DateTime startDate;
        DateTime endDate;
        string pidTag;
        DailyTrafficFile? liveToday = null;

        string periodKey;
        switch (_selectedKind)
        {
            case DateRangeKind.Last7Days:
                startDate = today.AddDays(-6);
                endDate = today;
                pidTag = "近 7 天";
                periodKey = "last7";
                liveToday = _aggregator.CreateTodaySnapshotReadOnly();
                break;
            case DateRangeKind.Last30Days:
                startDate = today.AddDays(-29);
                endDate = today;
                pidTag = "近 30 天";
                periodKey = "last30";
                liveToday = _aggregator.CreateTodaySnapshotReadOnly();
                break;
            case DateRangeKind.SingleDay when _selectedSingleDate.HasValue:
                startDate = _selectedSingleDate.Value.Date;
                endDate = startDate;
                pidTag = "历史";
                periodKey = $"day:{startDate:yyyy-MM-dd}";
                break;
            default:
                _cachedPeriodItems = new List<TrafficDisplayItem>();
                _cachedPeriodTotalUp = 0;
                _cachedPeriodTotalDown = 0;
                _cachedPeriodDaysWithData = 0;
                return;
        }

        var (entries, daysWithData) = _storage.AggregateDateRange(startDate, endDate, liveToday);
        var items = new List<TrafficDisplayItem>(entries.Count);
        long totalUp = 0;
        long totalDown = 0;

        foreach (var app in entries)
        {
            totalUp += app.UploadBytes;
            totalDown += app.DownloadBytes;
            items.Add(new TrafficDisplayItem
            {
                RowKey = $"period:{periodKey}:{app.AppKey}",
                AppKey = app.AppKey,
                Pid = null,
                PidLabel = pidTag,
                ProcessName = app.ProcessName,
                DisplayName = app.DisplayName,
                ExecutablePath = app.ExecutablePath,
                UploadSpeedBps = 0,
                DownloadSpeedBps = 0,
                PeriodUploadBytes = app.UploadBytes,
                PeriodDownloadBytes = app.DownloadBytes
            });
        }

        _cachedPeriodItems = items;
        _cachedPeriodTotalUp = totalUp;
        _cachedPeriodTotalDown = totalDown;
        _cachedPeriodDaysWithData = daysWithData;
    }

    private void RenderPeriodView()
    {
        string prefix = _selectedKind switch
        {
            DateRangeKind.Last7Days => "近 7 天",
            DateRangeKind.Last30Days => "近 30 天",
            DateRangeKind.SingleDay when _selectedSingleDate.HasValue =>
                _selectedSingleDate.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            _ => "所选周期"
        };

        TxtTotalUpSpeed.Text = "—";
        TxtTotalDownSpeed.Text = "—";
        TxtPeriodTotalUp.Text = $"{prefix}上行 {ByteFormatter.FormatBytes(_cachedPeriodTotalUp)}";
        TxtPeriodTotalDown.Text = $"{prefix}下行 {ByteFormatter.FormatBytes(_cachedPeriodTotalDown)}";
        TxtPeriodGrandTotal.Text = ByteFormatter.FormatBytes(_cachedPeriodTotalUp + _cachedPeriodTotalDown);
        TxtActiveSummary.Text = _selectedKind is DateRangeKind.Last7Days or DateRangeKind.Last30Days
            ? $"{prefix}（共 {_cachedPeriodDaysWithData} 天有记录）· {_cachedPeriodItems.Count} 个软件"
            : $"{prefix} 历史账单 · 共 {_cachedPeriodItems.Count} 个软件产生流量";

        UpdateRatioBar(_cachedPeriodTotalUp, _cachedPeriodTotalDown);
        ClearSparklines();

        ColUploadSpeed.Width = 0;
        ColDownloadSpeed.Width = 0;
        AdjustAppNameColumnWidth();

        ChkMergeSameApp.IsEnabled = false;

        BindItemsToList(FilterAndSort(_cachedPeriodItems, isLive: false));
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

    private void RenderSparklines()
    {
        _aggregator.CopySpeedHistory(_upSparkBuffer, _downSparkBuffer);
        RenderSingleSparkline(_upSparkBuffer, CanvasUpSparkline, PolyUpLine, PolyUpArea);
        RenderSingleSparkline(_downSparkBuffer, CanvasDownSparkline, PolyDownLine, PolyDownArea);
    }

    private void ClearSparklines()
    {
        PolyUpLine.Points.Clear();
        PolyUpArea.Points.Clear();
        PolyDownLine.Points.Clear();
        PolyDownArea.Points.Clear();
    }

    private static void RenderSingleSparkline(
        long[] values,
        Canvas canvas,
        System.Windows.Shapes.Polyline line,
        System.Windows.Shapes.Polygon area)
    {
        double width = canvas.Width;
        double height = canvas.Height;
        if (width <= 0 || height <= 0 || values.Length < 2)
            return;

        long maxVal = 1024;
        for (int i = 0; i < values.Length; i++)
        {
            if (values[i] > maxVal)
                maxVal = values[i];
        }

        double topPad = 4.0;
        double bottomPad = 2.0;
        double usableHeight = Math.Max(4.0, height - topPad - bottomPad);
        double stepX = width / (values.Length - 1);

        var linePoints = new PointCollection(values.Length);
        var areaPoints = new PointCollection(values.Length + 2);
        areaPoints.Add(new System.Windows.Point(0, height));

        for (int i = 0; i < values.Length; i++)
        {
            double x = i * stepX;
            double ratio = (double)values[i] / maxVal;
            double y = height - bottomPad - (ratio * usableHeight);
            var pt = new System.Windows.Point(x, y);
            linePoints.Add(pt);
            areaPoints.Add(pt);
        }

        areaPoints.Add(new System.Windows.Point(width, height));

        line.Points = linePoints;
        area.Points = areaPoints;
    }

    private List<TrafficDisplayItem> GetCurrentFilteredItems()
    {
        if (IsViewingToday && _latestSnapshot != null)
            return FilterAndSort(_latestSnapshot.Items, isLive: true);

        return FilterAndSort(_cachedPeriodItems, isLive: false);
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
        long maxTotalBytes = 0;
        for (int i = 0; i < items.Count; i++)
        {
            if (items[i].PeriodTotalBytes > maxTotalBytes)
                maxTotalBytes = items[i].PeriodTotalBytes;
        }

        // 快速路径：行数量与 RowKey 顺序未变化时原地刷新属性，零容器重建、零滚动抖动
        if (_rows.Count == items.Count)
        {
            bool sameOrder = true;
            for (int i = 0; i < items.Count; i++)
            {
                if (!string.Equals(_rows[i].Source.RowKey, items[i].RowKey, StringComparison.Ordinal))
                {
                    sameOrder = false;
                    break;
                }
            }

            if (sameOrder)
            {
                for (int i = 0; i < items.Count; i++)
                {
                    double share = maxTotalBytes > 0 ? (double)items[i].PeriodTotalBytes / maxTotalBytes : 0.0;
                    _rows[i].Update(items[i], share);
                }

                UpdateEmptyState();
                return;
            }
        }

        string? selectedRowKey = (LstTraffic.SelectedItem as TrafficRowViewModel)?.Source.RowKey;

        _rows.Clear();
        TrafficRowViewModel? reselect = null;
        for (int i = 0; i < items.Count; i++)
        {
            var item = items[i];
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
        else if (!IsViewingToday)
        {
            TxtEmptyTitle.Text = $"{TxtSelectedDateLabel.Text} 暂无记录";
            TxtEmptySubTitle.Text = "该时间范围内未记录到任何软件流量";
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
            header.Foreground = HeaderActiveBrush;
        }
        else
        {
            header.Content = baseTitle;
            header.Foreground = HeaderNormalBrush;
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

    private void OnDatePickerPopupOpened(object? sender, EventArgs e)
    {
        DateTime today = ParseTodayDate(_aggregator.CurrentDate);
        _datesWithData = _storage.GetDatesWithData(today.AddDays(-29), today.AddDays(-1));

        DateTime focusDate = _selectedKind == DateRangeKind.SingleDay && _selectedSingleDate.HasValue
            ? _selectedSingleDate.Value
            : today;
        _calendarDisplayMonth = new DateTime(focusDate.Year, focusDate.Month, 1);

        RenderCalendarPopup();
    }

    private void OnPresetTodayClick(object sender, RoutedEventArgs e)
    {
        SelectDateRange(DateRangeKind.Today);
    }

    private void OnPresetLast7Click(object sender, RoutedEventArgs e)
    {
        SelectDateRange(DateRangeKind.Last7Days);
    }

    private void OnPresetLast30Click(object sender, RoutedEventArgs e)
    {
        SelectDateRange(DateRangeKind.Last30Days);
    }

    private void OnPrevMonthClick(object sender, RoutedEventArgs e)
    {
        _calendarDisplayMonth = _calendarDisplayMonth.AddMonths(-1);
        RenderCalendarPopup();
    }

    private void OnNextMonthClick(object sender, RoutedEventArgs e)
    {
        _calendarDisplayMonth = _calendarDisplayMonth.AddMonths(1);
        RenderCalendarPopup();
    }

    private void OnSearchTextChanged(object sender, TextChangedEventArgs e)
    {
        bool empty = string.IsNullOrEmpty(TxtSearch.Text);
        TxtSearchPlaceholder.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        BtnClearSearch.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;

        if (IsViewingToday && _latestSnapshot != null)
            RenderTodayView(_latestSnapshot);
        else
            RenderPeriodView();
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

        if (IsViewingToday && _latestSnapshot != null)
        {
            var snapshot = _aggregator.GetDisplaySnapshot(_settings);
            _latestSnapshot = snapshot;
            RenderTodayView(snapshot);
        }
        else
        {
            RenderPeriodView();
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

        if (IsViewingToday && _latestSnapshot != null)
            RenderTodayView(_latestSnapshot);
        else
            RenderPeriodView();
    }

    private void OnAutoStartCheckClick(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents)
            return;

        bool target = ChkAutoStart.IsChecked == true;
        AutoStartToggled?.Invoke(target);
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
        OpenSettingsRequested?.Invoke();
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
