using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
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

    // 静态缓存 PropertyChangedEventArgs，消除每秒刷新时的事件参数堆分配与全属性 string.Empty 广播
    private static readonly PropertyChangedEventArgs IconArgs = new(nameof(Icon));
    private static readonly PropertyChangedEventArgs ShareBarWidthArgs = new(nameof(ShareBarWidth));
    private static readonly PropertyChangedEventArgs DisplayNameArgs = new(nameof(DisplayName));
    private static readonly PropertyChangedEventArgs SubTitleArgs = new(nameof(SubTitle));
    private static readonly PropertyChangedEventArgs TooltipPathArgs = new(nameof(TooltipPath));
    private static readonly PropertyChangedEventArgs PidLabelArgs = new(nameof(PidLabel));
    private static readonly PropertyChangedEventArgs UploadSpeedTextArgs = new(nameof(UploadSpeedText));
    private static readonly PropertyChangedEventArgs DownloadSpeedTextArgs = new(nameof(DownloadSpeedText));
    private static readonly PropertyChangedEventArgs PeriodUploadTextArgs = new(nameof(PeriodUploadText));
    private static readonly PropertyChangedEventArgs PeriodDownloadTextArgs = new(nameof(PeriodDownloadText));
    private static readonly PropertyChangedEventArgs PeriodTotalTextArgs = new(nameof(PeriodTotalText));
    private static readonly PropertyChangedEventArgs ActiveDotVisibilityArgs = new(nameof(ActiveDotVisibility));
    private static readonly PropertyChangedEventArgs NameBrushArgs = new(nameof(NameBrush));
    private static readonly PropertyChangedEventArgs UploadSpeedWeightArgs = new(nameof(UploadSpeedWeight));
    private static readonly PropertyChangedEventArgs UploadSpeedBrushArgs = new(nameof(UploadSpeedBrush));
    private static readonly PropertyChangedEventArgs DownloadSpeedWeightArgs = new(nameof(DownloadSpeedWeight));
    private static readonly PropertyChangedEventArgs DownloadSpeedBrushArgs = new(nameof(DownloadSpeedBrush));

    private TrafficDisplayItem _source;
    private ImageSource _icon;
    private double _shareBarWidth;

    private string _subTitle;
    private string _tooltipPath;
    private string _uploadSpeedText;
    private string _downloadSpeedText;
    private string _periodUploadText;
    private string _periodDownloadText;
    private string _periodTotalText;

    public event PropertyChangedEventHandler? PropertyChanged;

    public TrafficRowViewModel(TrafficDisplayItem source, ImageSource icon, double trafficShareRatio)
    {
        _source = source;
        _icon = icon;
        _shareBarWidth = ComputeShareBarWidth(source.PeriodTotalBytes, trafficShareRatio);

        _subTitle = ComputeSubTitle(source);
        _tooltipPath = ComputeTooltipPath(source);
        _uploadSpeedText = source.UploadSpeedBps > 0 ? ByteFormatter.FormatSpeed(source.UploadSpeedBps) : "—";
        _downloadSpeedText = source.DownloadSpeedBps > 0 ? ByteFormatter.FormatSpeed(source.DownloadSpeedBps) : "—";
        _periodUploadText = ByteFormatter.FormatBytes(source.PeriodUploadBytes);
        _periodDownloadText = ByteFormatter.FormatBytes(source.PeriodDownloadBytes);
        _periodTotalText = ByteFormatter.FormatBytes(source.PeriodTotalBytes);
    }

    public TrafficDisplayItem Source => _source;
    public ImageSource Icon => _icon;
    public double ShareBarWidth => _shareBarWidth;

    public string DisplayName => _source.DisplayName;
    public string SubTitle => _subTitle;
    public string TooltipPath => _tooltipPath;
    public string PidLabel => _source.PidLabel;
    public string UploadSpeedText => _uploadSpeedText;
    public string DownloadSpeedText => _downloadSpeedText;
    public string PeriodUploadText => _periodUploadText;
    public string PeriodDownloadText => _periodDownloadText;
    public string PeriodTotalText => _periodTotalText;

    public Visibility ActiveDotVisibility => _source.IsActiveNow ? Visibility.Visible : Visibility.Collapsed;
    public FontWeight UploadSpeedWeight => _source.UploadSpeedBps > 0 ? FontWeights.SemiBold : FontWeights.Normal;
    public FontWeight DownloadSpeedWeight => _source.DownloadSpeedBps > 0 ? FontWeights.SemiBold : FontWeights.Normal;

    public System.Windows.Media.Brush NameBrush => _source.IsActiveNow ? ActiveNameBrush : IdleNameBrush;
    public System.Windows.Media.Brush UploadSpeedBrush => _source.UploadSpeedBps > 0 ? ActiveUpBrush : ZeroSpeedBrush;
    public System.Windows.Media.Brush DownloadSpeedBrush => _source.DownloadSpeedBps > 0 ? ActiveDownBrush : ZeroSpeedBrush;

    public void UpdateIcon(ImageSource icon)
    {
        if (ReferenceEquals(_icon, icon))
            return;

        _icon = icon;
        PropertyChanged?.Invoke(this, IconArgs);
    }

    /// <summary>
    /// 精细化原地更新：仅对真正发生变化的绑定属性发送精准 PropertyChanged 通知，避免全属性重求值。
    /// </summary>
    public void Update(TrafficDisplayItem next, double trafficShareRatio)
    {
        var prev = _source;
        double nextShareWidth = ComputeShareBarWidth(next.PeriodTotalBytes, trafficShareRatio);

        bool prevActive = prev.IsActiveNow;
        bool nextActive = next.IsActiveNow;
        bool prevHasUp = prev.UploadSpeedBps > 0;
        bool nextHasUp = next.UploadSpeedBps > 0;
        bool prevHasDown = prev.DownloadSpeedBps > 0;
        bool nextHasDown = next.DownloadSpeedBps > 0;

        bool upSpeedChanged = prev.UploadSpeedBps != next.UploadSpeedBps;
        bool downSpeedChanged = prev.DownloadSpeedBps != next.DownloadSpeedBps;
        bool periodUpChanged = prev.PeriodUploadBytes != next.PeriodUploadBytes;
        bool periodDownChanged = prev.PeriodDownloadBytes != next.PeriodDownloadBytes;
        bool periodTotalChanged = prev.PeriodTotalBytes != next.PeriodTotalBytes;
        bool shareChanged = Math.Abs(_shareBarWidth - nextShareWidth) > 0.2;
        bool pidLabelChanged = !string.Equals(prev.PidLabel, next.PidLabel, StringComparison.Ordinal);
        bool nameChanged = !string.Equals(prev.DisplayName, next.DisplayName, StringComparison.Ordinal);
        bool pathChanged = !string.Equals(prev.ExecutablePath, next.ExecutablePath, StringComparison.Ordinal);

        _source = next;
        if (shareChanged)
            _shareBarWidth = nextShareWidth;

        var handler = PropertyChanged;
        if (handler == null)
        {
            if (upSpeedChanged)
                _uploadSpeedText = nextHasUp ? ByteFormatter.FormatSpeed(next.UploadSpeedBps) : "—";
            if (downSpeedChanged)
                _downloadSpeedText = nextHasDown ? ByteFormatter.FormatSpeed(next.DownloadSpeedBps) : "—";
            if (periodUpChanged)
                _periodUploadText = ByteFormatter.FormatBytes(next.PeriodUploadBytes);
            if (periodDownChanged)
                _periodDownloadText = ByteFormatter.FormatBytes(next.PeriodDownloadBytes);
            if (periodTotalChanged)
                _periodTotalText = ByteFormatter.FormatBytes(next.PeriodTotalBytes);
            if (nameChanged || pathChanged)
            {
                _subTitle = ComputeSubTitle(next);
                _tooltipPath = ComputeTooltipPath(next);
            }
            return;
        }

        if (upSpeedChanged)
        {
            string formatted = nextHasUp ? ByteFormatter.FormatSpeed(next.UploadSpeedBps) : "—";
            if (!string.Equals(_uploadSpeedText, formatted, StringComparison.Ordinal))
            {
                _uploadSpeedText = formatted;
                handler(this, UploadSpeedTextArgs);
            }
            if (prevHasUp != nextHasUp)
            {
                handler(this, UploadSpeedWeightArgs);
                handler(this, UploadSpeedBrushArgs);
            }
        }

        if (downSpeedChanged)
        {
            string formatted = nextHasDown ? ByteFormatter.FormatSpeed(next.DownloadSpeedBps) : "—";
            if (!string.Equals(_downloadSpeedText, formatted, StringComparison.Ordinal))
            {
                _downloadSpeedText = formatted;
                handler(this, DownloadSpeedTextArgs);
            }
            if (prevHasDown != nextHasDown)
            {
                handler(this, DownloadSpeedWeightArgs);
                handler(this, DownloadSpeedBrushArgs);
            }
        }

        if (prevActive != nextActive)
        {
            handler(this, ActiveDotVisibilityArgs);
            handler(this, NameBrushArgs);
        }

        if (periodUpChanged)
        {
            string formatted = ByteFormatter.FormatBytes(next.PeriodUploadBytes);
            if (!string.Equals(_periodUploadText, formatted, StringComparison.Ordinal))
            {
                _periodUploadText = formatted;
                handler(this, PeriodUploadTextArgs);
            }
        }

        if (periodDownChanged)
        {
            string formatted = ByteFormatter.FormatBytes(next.PeriodDownloadBytes);
            if (!string.Equals(_periodDownloadText, formatted, StringComparison.Ordinal))
            {
                _periodDownloadText = formatted;
                handler(this, PeriodDownloadTextArgs);
            }
        }

        if (periodTotalChanged)
        {
            string formatted = ByteFormatter.FormatBytes(next.PeriodTotalBytes);
            if (!string.Equals(_periodTotalText, formatted, StringComparison.Ordinal))
            {
                _periodTotalText = formatted;
                handler(this, PeriodTotalTextArgs);
            }
        }

        if (shareChanged)
            handler(this, ShareBarWidthArgs);

        if (pidLabelChanged)
            handler(this, PidLabelArgs);

        if (nameChanged || pathChanged)
        {
            if (nameChanged)
                handler(this, DisplayNameArgs);

            string nextSub = ComputeSubTitle(next);
            if (!string.Equals(_subTitle, nextSub, StringComparison.Ordinal))
            {
                _subTitle = nextSub;
                handler(this, SubTitleArgs);
            }

            string nextTooltip = ComputeTooltipPath(next);
            if (!string.Equals(_tooltipPath, nextTooltip, StringComparison.Ordinal))
            {
                _tooltipPath = nextTooltip;
                handler(this, TooltipPathArgs);
            }
        }
    }

    private static string ComputeSubTitle(TrafficDisplayItem item)
    {
        return string.Equals(item.DisplayName, item.ProcessName, StringComparison.OrdinalIgnoreCase)
            ? (string.IsNullOrEmpty(item.ExecutablePath) ? "系统进程" : Path.GetFileName(item.ExecutablePath))
            : item.ProcessName;
    }

    private static string ComputeTooltipPath(TrafficDisplayItem item)
    {
        return string.IsNullOrWhiteSpace(item.ExecutablePath)
            ? $"{item.DisplayName} ({item.ProcessName})"
            : item.ExecutablePath;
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

/// <summary>
/// 主窗口被延迟销毁前保留的轻量界面状态，便于下次重新创建窗口时无缝恢复布局与排序。
/// </summary>
public sealed record MainWindowViewState(
    double Left,
    double Top,
    double Width,
    double Height,
    bool WasMaximized,
    string SortColumn,
    bool SortDescending);

public partial class MainWindow : Window
{
    private const int CalendarPoolSize = 42;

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
    private static readonly PointCollection EmptyPoints = CreateFrozenEmptyPoints();

    // 静态无闭包排序比较器，彻底消除 FilterAndSort 中的 LINQ 迭代器与闭包堆分配
    private static readonly Comparison<TrafficDisplayItem> CmpDefaultLive = (a, b) =>
    {
        int c = b.TotalSpeedBps.CompareTo(a.TotalSpeedBps);
        return c != 0 ? c : b.PeriodTotalBytes.CompareTo(a.PeriodTotalBytes);
    };
    private static readonly Comparison<TrafficDisplayItem> CmpNameAsc = (a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.DisplayName, b.DisplayName);
    private static readonly Comparison<TrafficDisplayItem> CmpNameDesc = (a, b) => StringComparer.OrdinalIgnoreCase.Compare(b.DisplayName, a.DisplayName);
    private static readonly Comparison<TrafficDisplayItem> CmpPidAsc = (a, b) => (a.Pid ?? int.MaxValue).CompareTo(b.Pid ?? int.MaxValue);
    private static readonly Comparison<TrafficDisplayItem> CmpPidDesc = (a, b) => (b.Pid ?? -1).CompareTo(a.Pid ?? -1);
    private static readonly Comparison<TrafficDisplayItem> CmpUpSpeedAsc = (a, b) =>
    {
        int c = a.UploadSpeedBps.CompareTo(b.UploadSpeedBps);
        return c != 0 ? c : a.PeriodUploadBytes.CompareTo(b.PeriodUploadBytes);
    };
    private static readonly Comparison<TrafficDisplayItem> CmpUpSpeedDesc = (a, b) =>
    {
        int c = b.UploadSpeedBps.CompareTo(a.UploadSpeedBps);
        return c != 0 ? c : b.PeriodUploadBytes.CompareTo(a.PeriodUploadBytes);
    };
    private static readonly Comparison<TrafficDisplayItem> CmpDownSpeedAsc = (a, b) =>
    {
        int c = a.DownloadSpeedBps.CompareTo(b.DownloadSpeedBps);
        return c != 0 ? c : a.PeriodDownloadBytes.CompareTo(b.PeriodDownloadBytes);
    };
    private static readonly Comparison<TrafficDisplayItem> CmpDownSpeedDesc = (a, b) =>
    {
        int c = b.DownloadSpeedBps.CompareTo(a.DownloadSpeedBps);
        return c != 0 ? c : b.PeriodDownloadBytes.CompareTo(a.PeriodDownloadBytes);
    };
    private static readonly Comparison<TrafficDisplayItem> CmpTotalUpAsc = (a, b) => a.PeriodUploadBytes.CompareTo(b.PeriodUploadBytes);
    private static readonly Comparison<TrafficDisplayItem> CmpTotalUpDesc = (a, b) => b.PeriodUploadBytes.CompareTo(a.PeriodUploadBytes);
    private static readonly Comparison<TrafficDisplayItem> CmpTotalDownAsc = (a, b) => a.PeriodDownloadBytes.CompareTo(b.PeriodDownloadBytes);
    private static readonly Comparison<TrafficDisplayItem> CmpTotalDownDesc = (a, b) => b.PeriodDownloadBytes.CompareTo(a.PeriodDownloadBytes);
    private static readonly Comparison<TrafficDisplayItem> CmpGrandTotalAsc = (a, b) => a.PeriodTotalBytes.CompareTo(b.PeriodTotalBytes);
    private static readonly Comparison<TrafficDisplayItem> CmpGrandTotalDesc = (a, b) => b.PeriodTotalBytes.CompareTo(a.PeriodTotalBytes);

    private readonly AppSettings _settings;
    private readonly StorageService _storage;
    private readonly TrafficAggregator _aggregator;
    private readonly EtwNetworkMonitor _monitor;
    private readonly IconService _iconService;

    private readonly ObservableCollection<TrafficRowViewModel> _rows = new();
    private readonly Dictionary<string, TrafficRowViewModel> _rowMap = new(StringComparer.Ordinal);
    private readonly HashSet<string> _targetKeysBuffer = new(StringComparer.Ordinal);
    private readonly List<TrafficDisplayItem> _filteredBuffer = new(64);
    private readonly long[] _upSparkBuffer = new long[TrafficAggregator.SparklineCapacity];
    private readonly long[] _downSparkBuffer = new long[TrafficAggregator.SparklineCapacity];

    // 日历按钮池（一次创建 42 个复用到关闭，避免翻月/打开重复构造视觉树）
    private readonly System.Windows.Controls.Button[] _calendarButtons = new System.Windows.Controls.Button[CalendarPoolSize];
    private readonly DateTime[] _calendarButtonDates = new DateTime[CalendarPoolSize];
    private bool _calendarButtonsInitialized;

    private readonly DispatcherTimer _searchDebounceTimer;

    private LiveTrafficSnapshot? _latestSnapshot;
    private DateRangeKind _selectedKind = DateRangeKind.Today;
    private DateTime? _selectedSingleDate;
    private DateTime _calendarDisplayMonth = new(DateTime.Today.Year, DateTime.Today.Month, 1);
    private HashSet<string> _datesWithData = new(StringComparer.Ordinal);
    private List<TrafficDisplayItem> _cachedPeriodItems = new();
    private long _cachedPeriodTotalUp;
    private long _cachedPeriodTotalDown;
    private int _cachedPeriodDaysWithData;
    private int _periodLoadVersion;
    private int _calendarLoadVersion;
    private bool _suppressUiEvents;

    // 顶部遥测卡片与占比条/波形渲染变更去重缓存
    private bool _hasRenderedLiveHeader;
    private long _lastHeaderUpSpeed = -1;
    private long _lastHeaderDownSpeed = -1;
    private long _lastHeaderTodayUp = -1;
    private long _lastHeaderTodayDown = -1;
    private int _lastHeaderActiveCount = -1;
    private int _lastHeaderItemCount = -1;
    private double _lastRatioUpPct = -1;
    private bool _upSparkWasAllZero;
    private bool _downSparkWasAllZero;

    private bool IsViewingToday => _selectedKind == DateRangeKind.Today;

    private MonitorState? _lastBannerState;
    private string? _lastBannerMessage;

    private string _sortColumn = "Default";
    private bool _sortDescending = true;
    private bool _isClosed;

    public bool AllowRealClose { get; set; }
    public bool HasActiveDialog { get; private set; }

    public event Action<bool>? AutoStartToggled;
    public event Action? OpenAlertHistoryRequested;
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
        bool initialAutoStartEnabled,
        int initialUnreadAlertCount = 0,
        MainWindowViewState? initialViewState = null)
    {
        InitializeComponent();

        _settings = settings;
        _storage = storage;
        _aggregator = aggregator;
        _monitor = monitor;
        _iconService = iconService;

        if (initialViewState != null)
        {
            ApplyViewState(initialViewState);
        }

        Icon = _iconService.AppWindowIcon;
        LstTraffic.ItemsSource = _rows;

        _iconService.IconLoaded += OnIconLoadedFromBackground;

        _searchDebounceTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(120)
        };
        _searchDebounceTimer.Tick += (_, _) =>
        {
            _searchDebounceTimer.Stop();
            RefreshFilteredListOnly();
        };

        SourceInitialized += (_, _) => EnableDarkTitleBar();
        Loaded += (_, _) =>
        {
            AdjustAppNameColumnWidth();
            UpdateColumnHeaderSortIndicators();
            if (IsViewingToday)
                RenderSparklines();
        };

        _suppressUiEvents = true;
        ChkHideZero.IsChecked = _settings.HideZeroTraffic;
        ChkMergeSameApp.IsChecked = _settings.MergeSameAppProcesses;
        ChkAutoStart.IsChecked = initialAutoStartEnabled;
        _suppressUiEvents = false;

        UpdateSelectedDateTriggerLabel();
        UpdateUnreadAlertCount(initialUnreadAlertCount);
        RefreshDateSelectorAsync();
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

    private static PointCollection CreateFrozenEmptyPoints()
    {
        var points = new PointCollection(0);
        points.Freeze();
        return points;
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

    public MainWindowViewState CaptureViewState()
    {
        bool maximized = WindowState == WindowState.Maximized;
        Rect bounds = maximized && !RestoreBounds.IsEmpty
            ? RestoreBounds
            : new Rect(Left, Top, Width, Height);

        return new MainWindowViewState(
            bounds.Left,
            bounds.Top,
            bounds.Width,
            bounds.Height,
            maximized,
            _sortColumn,
            _sortDescending);
    }

    private void ApplyViewState(MainWindowViewState state)
    {
        _sortColumn = string.IsNullOrEmpty(state.SortColumn) ? "Default" : state.SortColumn;
        _sortDescending = state.SortDescending;

        if (!double.IsNaN(state.Width) && !double.IsInfinity(state.Width) && state.Width >= MinWidth)
            Width = state.Width;
        if (!double.IsNaN(state.Height) && !double.IsInfinity(state.Height) && state.Height >= MinHeight)
            Height = state.Height;

        if (!double.IsNaN(state.Left) && !double.IsInfinity(state.Left) &&
            !double.IsNaN(state.Top) && !double.IsInfinity(state.Top))
        {
            double vLeft = SystemParameters.VirtualScreenLeft;
            double vTop = SystemParameters.VirtualScreenTop;
            double vRight = vLeft + SystemParameters.VirtualScreenWidth;
            double vBottom = vTop + SystemParameters.VirtualScreenHeight;

            // 仅当原窗口至少部分仍在当前虚拟桌面可视范围内时恢复坐标（防多屏拔出后落到屏外）
            if (state.Left + Width > vLeft + 40 && state.Left < vRight - 40 &&
                state.Top + 40 > vTop && state.Top < vBottom - 40)
            {
                WindowStartupLocation = WindowStartupLocation.Manual;
                Left = state.Left;
                Top = state.Top;
            }
        }

        if (state.WasMaximized)
        {
            WindowState = WindowState.Maximized;
        }
    }

    private void OnIconLoadedFromBackground(string executablePath, ImageSource icon)
    {
        if (_isClosed)
            return;

        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            if (_isClosed)
                return;

            for (int i = 0; i < _rows.Count; i++)
            {
                var row = _rows[i];
                if (string.Equals(row.Source.ExecutablePath, executablePath, StringComparison.OrdinalIgnoreCase))
                {
                    row.UpdateIcon(icon);
                }
            }
        }));
    }

    public void SetFooterHint(string text)
    {
        TxtFooterHint.Text = text;
    }

    public void UpdateUnreadAlertCount(int count)
    {
        if (count <= 0)
        {
            BadgeUnreadAlerts.Visibility = Visibility.Collapsed;
            TxtUnreadAlertCount.Text = "0";
            return;
        }

        TxtUnreadAlertCount.Text = count > 99 ? "99+" : count.ToString(CultureInfo.InvariantCulture);
        BadgeUnreadAlerts.Visibility = Visibility.Visible;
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

    public void RefreshDateSelectorAsync()
    {
        DateTime today = ParseTodayDate(_aggregator.CurrentDate);
        DateTime oldestDay = today.AddDays(-29);
        int version = Interlocked.Increment(ref _calendarLoadVersion);

        Task.Run(() => _storage.GetDatesWithData(oldestDay, today.AddDays(-1)))
            .ContinueWith(t =>
            {
                if (!t.IsCompleted || t.IsFaulted)
                    return;

                var dates = t.Result;
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (_isClosed || version != _calendarLoadVersion)
                        return;

                    _datesWithData = dates;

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
                }));
            });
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

    private void EnsureCalendarButtonsInitialized()
    {
        if (_calendarButtonsInitialized)
            return;

        var dayStyle = (Style)FindResource("CalendarDayButtonStyle");
        CalendarDaysGrid.Children.Clear();

        for (int i = 0; i < CalendarPoolSize; i++)
        {
            var btn = new System.Windows.Controls.Button
            {
                Style = dayStyle,
                CommandParameter = i
            };
            btn.Click += OnCalendarDayButtonClick;
            _calendarButtons[i] = btn;
            CalendarDaysGrid.Children.Add(btn);
        }

        _calendarButtonsInitialized = true;
    }

    private void OnCalendarDayButtonClick(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button { CommandParameter: int index } &&
            index >= 0 && index < CalendarPoolSize)
        {
            SelectCalendarDay(_calendarButtonDates[index]);
        }
    }

    private void RenderCalendarPopup()
    {
        EnsureCalendarButtonsInitialized();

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

        // 3. 复用 42 个池化按钮刷新网格（零控件创建、零闭包委托分配）
        int daysInMonth = DateTime.DaysInMonth(_calendarDisplayMonth.Year, _calendarDisplayMonth.Month);
        int leadingDays = ((int)_calendarDisplayMonth.DayOfWeek + 6) % 7; // Monday=0 ... Sunday=6
        int totalRows = (leadingDays + daysInMonth + 6) / 7;
        int totalCells = totalRows * 7;

        DateTime gridStart = _calendarDisplayMonth.AddDays(-leadingDays);
        DateTime last7Start = today.AddDays(-6);

        for (int i = 0; i < CalendarPoolSize; i++)
        {
            var btn = _calendarButtons[i];
            if (i >= totalCells)
            {
                btn.Visibility = Visibility.Collapsed;
                continue;
            }

            btn.Visibility = Visibility.Visible;
            DateTime cellDate = gridStart.AddDays(i);
            _calendarButtonDates[i] = cellDate;
            btn.Content = cellDate.Day.ToString(CultureInfo.InvariantCulture);

            // 复位基础属性
            btn.Background = System.Windows.Media.Brushes.Transparent;
            btn.BorderBrush = System.Windows.Media.Brushes.Transparent;
            btn.FontWeight = FontWeights.Normal;
            btn.ToolTip = null;

            bool isCurrentMonth = cellDate.Month == _calendarDisplayMonth.Month && cellDate.Year == _calendarDisplayMonth.Year;

            if (!isCurrentMonth)
            {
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
                    btn.IsEnabled = true;
                    btn.Background = CalSelectedBg;
                    btn.Foreground = CalSelectedFg;
                    btn.FontWeight = FontWeights.Bold;
                    btn.Tag = "Selected";
                    btn.ToolTip = isToday ? $"{dateStr}（今日）" : $"{dateStr}（当前已选）";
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
                    btn.IsEnabled = true;
                    btn.Background = CalRangeBg;
                    btn.BorderBrush = CalRangeBorder;
                    btn.Foreground = CalNormalFg;
                    btn.FontWeight = isToday ? FontWeights.SemiBold : FontWeights.Normal;
                    btn.Tag = "InRange";
                    btn.ToolTip = isToday ? $"{dateStr}（今日，点击切换单日）" : $"{dateStr}（有记录，点击查看当日）";
                }
                else if (isToday)
                {
                    btn.IsEnabled = true;
                    btn.Background = CalTodayBg;
                    btn.BorderBrush = CalTodayBorder;
                    btn.Foreground = CalNormalFg;
                    btn.FontWeight = FontWeights.SemiBold;
                    btn.Tag = "Normal";
                    btn.ToolTip = $"{dateStr}（今日）";
                }
                else
                {
                    btn.IsEnabled = true;
                    btn.Foreground = CalNormalFg;
                    btn.Tag = "Normal";
                    btn.ToolTip = $"{dateStr}（有记录，点击查看当日）";
                }
            }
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
            ResetLiveHeaderCache();
            if (_latestSnapshot != null)
                RenderTodayView(_latestSnapshot);
        }
        else
        {
            _hasRenderedLiveHeader = false;
            ReloadSelectedPeriodDataAsync();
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

    private void ResetLiveHeaderCache()
    {
        _hasRenderedLiveHeader = false;
        _lastHeaderUpSpeed = -1;
        _lastHeaderDownSpeed = -1;
        _lastHeaderTodayUp = -1;
        _lastHeaderTodayDown = -1;
        _lastHeaderActiveCount = -1;
        _lastHeaderItemCount = -1;
        _upSparkWasAllZero = false;
        _downSparkWasAllZero = false;
    }

    public void ApplyLiveSnapshot(LiveTrafficSnapshot snapshot)
    {
        bool dateRolled = !string.Equals(_latestSnapshot?.CurrentDate, snapshot.CurrentDate, StringComparison.Ordinal) &&
                          _latestSnapshot != null;
        _latestSnapshot = snapshot;

        if (dateRolled)
        {
            RefreshDateSelectorAsync();
            if (!IsViewingToday)
                ReloadSelectedPeriodDataAsync();
        }

        if (!IsVisible || WindowState == WindowState.Minimized)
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
            ReloadSelectedPeriodDataAsync();
        }

        AdjustAppNameColumnWidth();
    }

    public void ExportCurrentViewCsv()
    {
        var items = GetCurrentFilteredItemsCopy();
        var (periodLabel, fileSuffix) = GetCurrentExportLabels();
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = "导出流量统计为 CSV",
            Filter = "CSV 表格文件 (*.csv)|*.csv",
            FileName = $"NetFlowLite_{fileSuffix}.csv"
        };

        HasActiveDialog = true;
        try
        {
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
        finally
        {
            HasActiveDialog = false;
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
        if (!_hasRenderedLiveHeader || _lastHeaderUpSpeed != snapshot.TotalUploadSpeedBps)
        {
            _lastHeaderUpSpeed = snapshot.TotalUploadSpeedBps;
            TxtTotalUpSpeed.Text = ByteFormatter.FormatSpeed(snapshot.TotalUploadSpeedBps);
        }

        if (!_hasRenderedLiveHeader || _lastHeaderDownSpeed != snapshot.TotalDownloadSpeedBps)
        {
            _lastHeaderDownSpeed = snapshot.TotalDownloadSpeedBps;
            TxtTotalDownSpeed.Text = ByteFormatter.FormatSpeed(snapshot.TotalDownloadSpeedBps);
        }

        bool todayTotalChanged = !_hasRenderedLiveHeader ||
                                 _lastHeaderTodayUp != snapshot.TodayTotalUploadBytes ||
                                 _lastHeaderTodayDown != snapshot.TodayTotalDownloadBytes;

        if (!_hasRenderedLiveHeader || _lastHeaderTodayUp != snapshot.TodayTotalUploadBytes)
        {
            _lastHeaderTodayUp = snapshot.TodayTotalUploadBytes;
            TxtPeriodTotalUp.Text = $"今日累计 {ByteFormatter.FormatBytes(snapshot.TodayTotalUploadBytes)}";
        }

        if (!_hasRenderedLiveHeader || _lastHeaderTodayDown != snapshot.TodayTotalDownloadBytes)
        {
            _lastHeaderTodayDown = snapshot.TodayTotalDownloadBytes;
            TxtPeriodTotalDown.Text = $"今日累计 {ByteFormatter.FormatBytes(snapshot.TodayTotalDownloadBytes)}";
        }

        if (todayTotalChanged)
        {
            TxtPeriodGrandTotal.Text = ByteFormatter.FormatBytes(snapshot.TodayTotalUploadBytes + snapshot.TodayTotalDownloadBytes);
            UpdateRatioBar(snapshot.TodayTotalUploadBytes, snapshot.TodayTotalDownloadBytes);
        }

        if (!_hasRenderedLiveHeader ||
            _lastHeaderActiveCount != snapshot.ActiveProcessCount ||
            _lastHeaderItemCount != snapshot.Items.Count)
        {
            _lastHeaderActiveCount = snapshot.ActiveProcessCount;
            _lastHeaderItemCount = snapshot.Items.Count;
            TxtActiveSummary.Text = $"当前活跃 {snapshot.ActiveProcessCount} 个进程 · 共 {snapshot.Items.Count} 条记录";
        }

        _hasRenderedLiveHeader = true;

        RenderSparklines();

        bool speedColumnsHidden = ColUploadSpeed.Width == 0;
        if (speedColumnsHidden)
        {
            ColUploadSpeed.Width = 116;
            ColDownloadSpeed.Width = 116;
            AdjustAppNameColumnWidth();
        }

        if (!ChkMergeSameApp.IsEnabled)
            ChkMergeSameApp.IsEnabled = true;

        FilterAndSortInto(snapshot.Items, isLive: true, _filteredBuffer);
        BindItemsToList(_filteredBuffer);
    }

    private void ReloadSelectedPeriodDataAsync()
    {
        DateTime today = ParseTodayDate(_aggregator.CurrentDate);
        DateRangeKind kind = _selectedKind;
        DateTime? singleDate = _selectedSingleDate;
        DateTime startDate;
        DateTime endDate;
        string pidTag;
        string periodKey;
        DailyTrafficFile? liveToday = null;

        switch (kind)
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
            case DateRangeKind.SingleDay when singleDate.HasValue:
                startDate = singleDate.Value.Date;
                endDate = startDate;
                pidTag = "历史";
                periodKey = $"day:{startDate:yyyy-MM-dd}";
                break;
            default:
                _cachedPeriodItems = new List<TrafficDisplayItem>();
                _cachedPeriodTotalUp = 0;
                _cachedPeriodTotalDown = 0;
                _cachedPeriodDaysWithData = 0;
                RenderPeriodView();
                return;
        }

        int version = Interlocked.Increment(ref _periodLoadVersion);

        Task.Run(() =>
        {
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

            return (items, totalUp, totalDown, daysWithData);
        }).ContinueWith(t =>
        {
            if (!t.IsCompleted || t.IsFaulted)
                return;

            var (items, totalUp, totalDown, daysWithData) = t.Result;
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (_isClosed || version != _periodLoadVersion || IsViewingToday)
                    return;

                _cachedPeriodItems = items;
                _cachedPeriodTotalUp = totalUp;
                _cachedPeriodTotalDown = totalDown;
                _cachedPeriodDaysWithData = daysWithData;
                RenderPeriodView();
            }));
        });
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

        if (ColUploadSpeed.Width != 0 || ColDownloadSpeed.Width != 0)
        {
            ColUploadSpeed.Width = 0;
            ColDownloadSpeed.Width = 0;
            AdjustAppNameColumnWidth();
        }

        if (ChkMergeSameApp.IsEnabled)
            ChkMergeSameApp.IsEnabled = false;

        FilterAndSortInto(_cachedPeriodItems, isLive: false, _filteredBuffer);
        BindItemsToList(_filteredBuffer);
    }

    private void RefreshFilteredListOnly()
    {
        if (IsViewingToday)
        {
            if (_latestSnapshot == null)
                return;
            FilterAndSortInto(_latestSnapshot.Items, isLive: true, _filteredBuffer);
        }
        else
        {
            FilterAndSortInto(_cachedPeriodItems, isLive: false, _filteredBuffer);
        }

        BindItemsToList(_filteredBuffer);
    }

    private void UpdateRatioBar(long upBytes, long downBytes)
    {
        long total = upBytes + downBytes;
        double upPct = total <= 0 ? 0.5 : Math.Max(0.03, (double)upBytes / total);
        double downPct = total <= 0 ? 0.5 : Math.Max(0.03, (double)downBytes / total);

        if (_lastRatioUpPct >= 0 && Math.Abs(_lastRatioUpPct - upPct) < 0.002)
            return;

        _lastRatioUpPct = upPct;
        BarUpRatio.Width = new GridLength(upPct, GridUnitType.Star);
        BarDownRatio.Width = new GridLength(downPct, GridUnitType.Star);
    }

    private void RenderSparklines()
    {
        _aggregator.CopySpeedHistory(_upSparkBuffer, _downSparkBuffer);
        RenderSingleSparkline(_upSparkBuffer, CanvasUpSparkline, PolyUpLine, PolyUpArea, ref _upSparkWasAllZero);
        RenderSingleSparkline(_downSparkBuffer, CanvasDownSparkline, PolyDownLine, PolyDownArea, ref _downSparkWasAllZero);
    }

    private void ClearSparklines()
    {
        // RenderSingleSparkline 会冻结 PointCollection，不可原地调用 .Clear()，改用共享的冻结空集合替换（零分配且线程/冻结安全）
        PolyUpLine.Points = EmptyPoints;
        PolyUpArea.Points = EmptyPoints;
        PolyDownLine.Points = EmptyPoints;
        PolyDownArea.Points = EmptyPoints;
        _upSparkWasAllZero = false;
        _downSparkWasAllZero = false;
    }

    private static void RenderSingleSparkline(
        long[] values,
        Canvas canvas,
        System.Windows.Shapes.Polyline line,
        System.Windows.Shapes.Polygon area,
        ref bool wasAllZero)
    {
        double width = canvas.Width;
        double height = canvas.Height;
        if (width <= 0 || height <= 0 || values.Length < 2)
            return;

        long maxRaw = 0;
        for (int i = 0; i < values.Length; i++)
        {
            if (values[i] > maxRaw)
                maxRaw = values[i];
        }

        // 连续 45 秒全为 0 且已绘制过平直底线时直接跳过，避免无效 PointCollection 分配与矢量重绘
        if (maxRaw == 0 && wasAllZero && line.Points.Count > 0)
            return;

        wasAllZero = maxRaw == 0;
        long maxVal = maxRaw > 1024 ? maxRaw : 1024;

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

        // 冻结 PointCollection，避免 WPF 挂载 Freezable 变更监听并加速渲染通道
        linePoints.Freeze();
        areaPoints.Freeze();

        line.Points = linePoints;
        area.Points = areaPoints;
    }

    private List<TrafficDisplayItem> GetCurrentFilteredItemsCopy()
    {
        var copy = new List<TrafficDisplayItem>(64);
        if (IsViewingToday && _latestSnapshot != null)
            FilterAndSortInto(_latestSnapshot.Items, isLive: true, copy);
        else
            FilterAndSortInto(_cachedPeriodItems, isLive: false, copy);
        return copy;
    }

    private void FilterAndSortInto(IReadOnlyList<TrafficDisplayItem> source, bool isLive, List<TrafficDisplayItem> dest)
    {
        dest.Clear();
        string keyword = TxtSearch.Text.Trim();
        bool hasKeyword = keyword.Length > 0;
        bool hideZero = _settings.HideZeroTraffic;

        for (int i = 0; i < source.Count; i++)
        {
            var item = source[i];
            if (hideZero)
            {
                if (isLive)
                {
                    if (item.TotalSpeedBps <= 0 && item.PeriodTotalBytes <= 0)
                        continue;
                }
                else if (item.PeriodTotalBytes <= 0)
                {
                    continue;
                }
            }

            if (hasKeyword &&
                !ContainsIgnoreCase(item.DisplayName, keyword) &&
                !ContainsIgnoreCase(item.ProcessName, keyword) &&
                !ContainsIgnoreCase(item.ExecutablePath, keyword) &&
                !ContainsIgnoreCase(item.PidLabel, keyword))
            {
                continue;
            }

            dest.Add(item);
        }

        if (dest.Count > 1)
        {
            dest.Sort(GetSortComparison(isLive));
        }
    }

    private Comparison<TrafficDisplayItem> GetSortComparison(bool isLive)
    {
        return (_sortColumn, _sortDescending) switch
        {
            ("Name", true) => CmpNameDesc,
            ("Name", false) => CmpNameAsc,
            ("Pid", true) => CmpPidDesc,
            ("Pid", false) => CmpPidAsc,
            ("UpSpeed", true) => CmpUpSpeedDesc,
            ("UpSpeed", false) => CmpUpSpeedAsc,
            ("DownSpeed", true) => CmpDownSpeedDesc,
            ("DownSpeed", false) => CmpDownSpeedAsc,
            ("TotalUp", true) => CmpTotalUpDesc,
            ("TotalUp", false) => CmpTotalUpAsc,
            ("TotalDown", true) => CmpTotalDownDesc,
            ("TotalDown", false) => CmpTotalDownAsc,
            ("GrandTotal", true) => CmpGrandTotalDesc,
            ("GrandTotal", false) => CmpGrandTotalAsc,
            _ => isLive ? CmpDefaultLive : CmpGrandTotalDesc
        };
    }

    /// <summary>
    /// 基于 RowKey 的原地差分同步：复用既有 TrafficRowViewModel，仅对差异项执行 RemoveAt/Insert/Move，
    /// 彻底消除网速排名变动时的整表 Clear()、闪烁、滚动抖动与重复 ViewModel/图标分配。
    /// </summary>
    private void BindItemsToList(List<TrafficDisplayItem> items)
    {
        long maxTotalBytes = 0;
        for (int i = 0; i < items.Count; i++)
        {
            if (items[i].PeriodTotalBytes > maxTotalBytes)
                maxTotalBytes = items[i].PeriodTotalBytes;
        }

        // 1. 标记目标行集合并反向移除消失的行
        _targetKeysBuffer.Clear();
        for (int i = 0; i < items.Count; i++)
        {
            _targetKeysBuffer.Add(items[i].RowKey);
        }

        for (int i = _rows.Count - 1; i >= 0; i--)
        {
            string key = _rows[i].Source.RowKey;
            if (!_targetKeysBuffer.Contains(key))
            {
                _rows.RemoveAt(i);
                _rowMap.Remove(key);
            }
        }

        // 2. 按目标顺序原地更新、移动或插入差异行
        for (int i = 0; i < items.Count; i++)
        {
            var item = items[i];
            double share = maxTotalBytes > 0 ? (double)item.PeriodTotalBytes / maxTotalBytes : 0.0;

            if (_rowMap.TryGetValue(item.RowKey, out var existingVm))
            {
                existingVm.Update(item, share);
                if (!ReferenceEquals(_rows[i], existingVm))
                {
                    int currentIndex = FindRowIndexFrom(existingVm, i + 1);
                    if (currentIndex > i)
                    {
                        _rows.Move(currentIndex, i);
                    }
                }
            }
            else
            {
                var vm = new TrafficRowViewModel(item, _iconService.GetIcon(item.ExecutablePath), share);
                _rowMap[item.RowKey] = vm;
                _rows.Insert(i, vm);
            }
        }

        UpdateEmptyState();
    }

    private int FindRowIndexFrom(TrafficRowViewModel target, int startIndex)
    {
        for (int i = startIndex; i < _rows.Count; i++)
        {
            if (ReferenceEquals(_rows[i], target))
                return i;
        }
        return -1;
    }

    private void UpdateEmptyState()
    {
        if (_rows.Count > 0)
        {
            if (EmptyStatePanel.Visibility != Visibility.Collapsed)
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

    protected override void OnClosed(EventArgs e)
    {
        _isClosed = true;
        Interlocked.Increment(ref _periodLoadVersion);
        Interlocked.Increment(ref _calendarLoadVersion);

        _searchDebounceTimer.Stop();
        _iconService.IconLoaded -= OnIconLoadedFromBackground;

        // 主动断开绑定与集合引用，确保延迟销毁后视觉树、行 ViewModel 与历史快照能被 GC 立即回收
        PopupDatePicker.IsOpen = false;
        LstTraffic.ItemsSource = null;
        _rows.Clear();
        _rowMap.Clear();
        _targetKeysBuffer.Clear();
        _filteredBuffer.Clear();
        _cachedPeriodItems.Clear();
        _datesWithData.Clear();
        _latestSnapshot = null;
        ClearSparklines();

        if (_calendarButtonsInitialized)
        {
            for (int i = 0; i < CalendarPoolSize; i++)
            {
                var btn = _calendarButtons[i];
                if (btn != null)
                {
                    btn.Click -= OnCalendarDayButtonClick;
                    _calendarButtons[i] = null!;
                }
            }
            CalendarDaysGrid.Children.Clear();
            _calendarButtonsInitialized = false;
        }

        Icon = null;
        base.OnClosed(e);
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
        DateTime focusDate = _selectedKind == DateRangeKind.SingleDay && _selectedSingleDate.HasValue
            ? _selectedSingleDate.Value
            : today;
        _calendarDisplayMonth = new DateTime(focusDate.Year, focusDate.Month, 1);

        // 先使用已缓存的有效日期瞬间渲染弹出，再异步刷新校验（命中内存缓存时几乎无感）
        RenderCalendarPopup();
        RefreshDateSelectorAsync();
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

        // 120ms 防抖且仅局部过滤列表，避免每次键入重绘顶部遥测卡片与波形图
        _searchDebounceTimer.Stop();
        if (empty)
            RefreshFilteredListOnly();
        else
            _searchDebounceTimer.Start();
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
        var storage = _storage;
        var settings = _settings;
        Task.Run(() => storage.SaveSettings(settings));

        if (IsViewingToday && _latestSnapshot != null)
        {
            var snapshot = _aggregator.GetDisplaySnapshot(_settings);
            _latestSnapshot = snapshot;
            RenderTodayView(snapshot);
        }
        else
        {
            RefreshFilteredListOnly();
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
        RefreshFilteredListOnly();
    }

    private void OnColumnGripperDragDelta(object sender, DragDeltaEventArgs e)
    {
        if (sender is not Thumb { TemplatedParent: GridViewColumnHeader { Column: GridViewColumn column } header })
            return;

        double currentWidth = double.IsNaN(column.Width) ? header.ActualWidth : column.Width;
        column.Width = Math.Max(48.0, Math.Round(currentWidth + e.HorizontalChange));
        e.Handled = true;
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

    private void OnOpenAlertHistoryClick(object sender, RoutedEventArgs e)
    {
        OpenAlertHistoryRequested?.Invoke();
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
