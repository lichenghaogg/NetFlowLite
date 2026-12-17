using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using NetFlowLite.Models;

namespace NetFlowLite.UI;

public partial class AlertSettingsWindow : Window
{
    private readonly AppSettings _settings;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    public AlertSettingsWindow(AppSettings settings, ImageSource? windowIcon = null)
    {
        InitializeComponent();
        _settings = settings;

        if (windowIcon != null)
            Icon = windowIcon;

        SourceInitialized += (_, _) => EnableDarkTitleBar();

        ChkEnableAlerts.IsChecked = settings.EnableAlerts;
        TxtUploadThreshold.Text = settings.UploadSpeedAlertMBps.ToString("0.##", CultureInfo.InvariantCulture);
        TxtDownloadThreshold.Text = settings.DownloadSpeedAlertMBps.ToString("0.##", CultureInfo.InvariantCulture);
        TxtDailyTotalThreshold.Text = settings.DailyTotalAlertGB.ToString("0.##", CultureInfo.InvariantCulture);
        TxtSustainedSeconds.Text = settings.SpeedAlertSustainedSeconds.ToString(CultureInfo.InvariantCulture);
        TxtCooldownMinutes.Text = settings.AlertCooldownMinutes.ToString(CultureInfo.InvariantCulture);
        ChkIgnoreLoopback.IsChecked = settings.IgnoreLoopback;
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

    private void OnSaveClick(object sender, RoutedEventArgs e)
    {
        if (!double.TryParse(TxtUploadThreshold.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double up) || up < 0 ||
            !double.TryParse(TxtDownloadThreshold.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double down) || down < 0 ||
            !double.TryParse(TxtDailyTotalThreshold.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double daily) || daily < 0 ||
            !int.TryParse(TxtSustainedSeconds.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int sustain) || sustain < 1 ||
            !int.TryParse(TxtCooldownMinutes.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int cooldown) || cooldown < 1)
        {
            System.Windows.MessageBox.Show(
                this,
                "请输入合法的非负数值（持续秒数与冷却分钟数至少为 1）。",
                "参数无效",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        _settings.EnableAlerts = ChkEnableAlerts.IsChecked == true;
        _settings.UploadSpeedAlertMBps = up;
        _settings.DownloadSpeedAlertMBps = down;
        _settings.DailyTotalAlertGB = daily;
        _settings.SpeedAlertSustainedSeconds = sustain;
        _settings.AlertCooldownMinutes = cooldown;
        _settings.IgnoreLoopback = ChkIgnoreLoopback.IsChecked == true;

        DialogResult = true;
        Close();
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
