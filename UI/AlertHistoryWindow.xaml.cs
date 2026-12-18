using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using NetFlowLite.Models;
using NetFlowLite.Services;

namespace NetFlowLite.UI;

public sealed class AlertRecordViewModel
{
    private static readonly SolidColorBrush UploadBg = CreateFrozenBrush(36, 245, 158, 11);
    private static readonly SolidColorBrush UploadBorder = CreateFrozenBrush(96, 245, 158, 11);
    private static readonly SolidColorBrush UploadFg = CreateFrozenBrush(251, 191, 36);

    private static readonly SolidColorBrush DownloadBg = CreateFrozenBrush(34, 56, 189, 248);
    private static readonly SolidColorBrush DownloadBorder = CreateFrozenBrush(96, 56, 189, 248);
    private static readonly SolidColorBrush DownloadFg = CreateFrozenBrush(56, 189, 248);

    private static readonly SolidColorBrush DailyBg = CreateFrozenBrush(38, 249, 115, 22);
    private static readonly SolidColorBrush DailyBorder = CreateFrozenBrush(104, 249, 115, 22);
    private static readonly SolidColorBrush DailyFg = CreateFrozenBrush(251, 146, 60);

    private static readonly SolidColorBrush DefaultBg = CreateFrozenBrush(36, 148, 163, 184);
    private static readonly SolidColorBrush DefaultBorder = CreateFrozenBrush(90, 148, 163, 184);
    private static readonly SolidColorBrush DefaultFg = CreateFrozenBrush(203, 213, 225);

    public AlertRecord Source { get; }
    public string Category => Source.Category;
    public string BadgeText { get; }
    public System.Windows.Media.Brush BadgeBackground { get; }
    public System.Windows.Media.Brush BadgeBorder { get; }
    public System.Windows.Media.Brush BadgeForeground { get; }
    public string AppTitle { get; }
    public string SubProcessText { get; }
    public string TimeText { get; }
    public string Message => Source.Message;
    public string TooltipPath { get; }

    public AlertRecordViewModel(AlertRecord source)
    {
        Source = source;

        switch (source.Category)
        {
            case "UploadSpeed":
                BadgeText = "高上行";
                BadgeBackground = UploadBg;
                BadgeBorder = UploadBorder;
                BadgeForeground = UploadFg;
                break;
            case "DownloadSpeed":
                BadgeText = "高下行";
                BadgeBackground = DownloadBg;
                BadgeBorder = DownloadBorder;
                BadgeForeground = DownloadFg;
                break;
            case "DailyTotal":
                BadgeText = "单日大流量";
                BadgeBackground = DailyBg;
                BadgeBorder = DailyBorder;
                BadgeForeground = DailyFg;
                break;
            default:
                BadgeText = string.IsNullOrWhiteSpace(source.Title) ? "流量提醒" : source.Title;
                BadgeBackground = DefaultBg;
                BadgeBorder = DefaultBorder;
                BadgeForeground = DefaultFg;
                break;
        }

        AppTitle = !string.IsNullOrWhiteSpace(source.DisplayName)
            ? source.DisplayName
            : (!string.IsNullOrWhiteSpace(source.ProcessName) ? source.ProcessName : source.Title);

        SubProcessText = !string.IsNullOrWhiteSpace(source.ProcessName) &&
                         !string.Equals(AppTitle, source.ProcessName, StringComparison.OrdinalIgnoreCase)
            ? $"({source.ProcessName})"
            : string.Empty;

        DateTime localTime = source.TimestampUtc.Kind == DateTimeKind.Utc
            ? source.TimestampUtc.ToLocalTime()
            : DateTime.SpecifyKind(source.TimestampUtc, DateTimeKind.Utc).ToLocalTime();

        TimeText = localTime.Date == DateTime.Today
            ? $"今日 {localTime:HH:mm:ss}"
            : localTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

        TooltipPath = !string.IsNullOrWhiteSpace(source.ExecutablePath)
            ? source.ExecutablePath
            : $"{source.Title}\n{source.Message}";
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
}

public partial class AlertHistoryWindow : Window
{
    private readonly StorageService _storage;
    private readonly List<AlertRecordViewModel> _allRecords = new();
    private readonly ObservableCollection<AlertRecordViewModel> _visibleRecords = new();
    private bool _isLoaded;
    private bool _isClosed;

    public event Action? OpenSettingsRequested;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    public AlertHistoryWindow(StorageService storage, ImageSource? windowIcon = null)
    {
        InitializeComponent();
        _storage = storage;

        if (windowIcon != null)
            Icon = windowIcon;

        LstAlerts.ItemsSource = _visibleRecords;
        SourceInitialized += (_, _) => EnableDarkTitleBar();
        Loaded += (_, _) => LoadHistoryAsync();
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

    private void LoadHistoryAsync()
    {
        Task.Run(() => _storage.LoadAlertHistory()).ContinueWith(t =>
        {
            if (!t.IsCompleted || t.IsFaulted || _isClosed)
                return;

            var records = t.Result;
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (_isClosed)
                    return;

                _allRecords.Clear();
                for (int i = 0; i < records.Count; i++)
                {
                    _allRecords.Add(new AlertRecordViewModel(records[i]));
                }

                _isLoaded = true;
                ApplyFilterAndRefresh();
            }));
        });
    }

    public void PrependRecord(AlertRecord record)
    {
        if (_isClosed)
            return;

        if (!_isLoaded)
            return;

        var vm = new AlertRecordViewModel(record);
        _allRecords.Insert(0, vm);
        if (_allRecords.Count > 200)
        {
            _allRecords.RemoveRange(200, _allRecords.Count - 200);
        }

        if (MatchesCurrentFilter(vm))
        {
            _visibleRecords.Insert(0, vm);
            if (_visibleRecords.Count > 200)
            {
                _visibleRecords.RemoveAt(_visibleRecords.Count - 1);
            }
        }

        UpdateSummaryAndEmptyState();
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
    }

    private void ApplyFilterAndRefresh()
    {
        _visibleRecords.Clear();
        for (int i = 0; i < _allRecords.Count; i++)
        {
            var vm = _allRecords[i];
            if (MatchesCurrentFilter(vm))
            {
                _visibleRecords.Add(vm);
            }
        }

        UpdateSummaryAndEmptyState();
    }

    private bool MatchesCurrentFilter(AlertRecordViewModel vm)
    {
        if (RbUpload.IsChecked == true && !string.Equals(vm.Category, "UploadSpeed", StringComparison.Ordinal))
            return false;
        if (RbDownload.IsChecked == true && !string.Equals(vm.Category, "DownloadSpeed", StringComparison.Ordinal))
            return false;
        if (RbDaily.IsChecked == true && !string.Equals(vm.Category, "DailyTotal", StringComparison.Ordinal))
            return false;

        string keyword = TxtSearch.Text.Trim();
        if (keyword.Length > 0)
        {
            if (!ContainsIgnoreCase(vm.AppTitle, keyword) &&
                !ContainsIgnoreCase(vm.Source.ProcessName, keyword) &&
                !ContainsIgnoreCase(vm.Message, keyword) &&
                !ContainsIgnoreCase(vm.Source.ExecutablePath, keyword))
            {
                return false;
            }
        }

        return true;
    }

    private void UpdateSummaryAndEmptyState()
    {
        int total = _allRecords.Count;
        int shown = _visibleRecords.Count;

        BtnClearAll.IsEnabled = total > 0;
        TxtSummary.Text = total == shown
            ? $"共 {total} 条历史告警 · 本地自动持久化保存"
            : $"筛选显示 {shown} / 共 {total} 条历史告警";

        if (shown > 0)
        {
            EmptyStatePanel.Visibility = Visibility.Collapsed;
            return;
        }

        EmptyStatePanel.Visibility = Visibility.Visible;
        if (total == 0)
        {
            TxtEmptyTitle.Text = "暂无异常流量告警记录";
            TxtEmptySubTitle.Text = "触发高上行、高下行或单日大流量提醒后，会自动持久化保存在这里";
        }
        else
        {
            TxtEmptyTitle.Text = "没有符合当前筛选条件的告警";
            TxtEmptySubTitle.Text = "尝试切换到“全部”分类，或清空右侧搜索关键词";
        }
    }

    private void OnFilterChanged(object sender, RoutedEventArgs e)
    {
        if (!_isLoaded)
            return;
        ApplyFilterAndRefresh();
    }

    private void OnSearchTextChanged(object sender, TextChangedEventArgs e)
    {
        bool empty = string.IsNullOrEmpty(TxtSearch.Text);
        TxtSearchPlaceholder.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        BtnClearSearch.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;

        if (_isLoaded)
            ApplyFilterAndRefresh();
    }

    private void OnClearSearchClick(object sender, RoutedEventArgs e)
    {
        TxtSearch.Clear();
        TxtSearch.Focus();
    }

    private void OnOpenSettingsClick(object sender, RoutedEventArgs e)
    {
        OpenSettingsRequested?.Invoke();
    }

    private void OnClearAllClick(object sender, RoutedEventArgs e)
    {
        if (_allRecords.Count == 0)
            return;

        var result = System.Windows.MessageBox.Show(
            this,
            "确定要清空全部本地告警记录吗？",
            "清空告警记录",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (result != MessageBoxResult.Yes)
            return;

        _allRecords.Clear();
        _visibleRecords.Clear();
        UpdateSummaryAndEmptyState();
        TxtFooterStatus.Text = "已清空全部告警记录";
        Task.Run(() => _storage.ClearAlertHistory());
    }

    private void OnAlertDoubleClick(object sender, MouseButtonEventArgs e)
    {
        LocateSelectedExecutable();
    }

    private void OnLocateExecutableClick(object sender, RoutedEventArgs e)
    {
        LocateSelectedExecutable();
    }

    private void OnCopyMessageClick(object sender, RoutedEventArgs e)
    {
        if (LstAlerts.SelectedItem is AlertRecordViewModel item)
        {
            string text = $"[{item.TimeText}] [{item.BadgeText}] {item.Message}";
            System.Windows.Clipboard.SetText(text);
            TxtFooterStatus.Text = "已复制告警详情到剪贴板";
        }
    }

    private void OnCopyPathClick(object sender, RoutedEventArgs e)
    {
        if (LstAlerts.SelectedItem is AlertRecordViewModel item &&
            !string.IsNullOrWhiteSpace(item.Source.ExecutablePath))
        {
            System.Windows.Clipboard.SetText(item.Source.ExecutablePath);
            TxtFooterStatus.Text = "已复制可执行文件路径到剪贴板";
        }
        else
        {
            TxtFooterStatus.Text = "该条告警记录无本地可执行文件路径";
        }
    }

    private void LocateSelectedExecutable()
    {
        if (LstAlerts.SelectedItem is not AlertRecordViewModel item)
            return;

        string path = item.Source.ExecutablePath;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            TxtFooterStatus.Text = "该条告警对应的程序没有可直接定位的本地可执行文件";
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

    private void OnCloseClick(object sender, RoutedEventArgs e)
    {
        Close();
    }

    protected override void OnClosed(EventArgs e)
    {
        _isClosed = true;
        LstAlerts.ItemsSource = null;
        _visibleRecords.Clear();
        _allRecords.Clear();
        Icon = null;
        base.OnClosed(e);
    }

    private static bool ContainsIgnoreCase(string? text, string keyword)
    {
        return !string.IsNullOrEmpty(text) &&
               text!.IndexOf(keyword, StringComparison.OrdinalIgnoreCase) >= 0;
    }
}
