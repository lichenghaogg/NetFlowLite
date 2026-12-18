using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using NetFlowLite.Services;

namespace NetFlowLite.UI;

/// <summary>
/// 系统托盘图标管理器：动态生成精致矢量图标、悬停显示实时网速、右键快捷菜单与异常流量气泡提醒。
/// </summary>
public sealed class TrayIconManager : IDisposable
{
    private readonly NotifyIcon _notifyIcon;
    private readonly ToolStripMenuItem _autoStartMenuItem;
    private readonly Icon _appIcon;
    private string _lastTooltipText = string.Empty;
    private bool _lastBalloonIsAlert;

    public event Action? ToggleMainWindowRequested;
    public event Action? OpenAlertHistoryRequested;
    public event Action? OpenSettingsRequested;
    public event Action? ExportCsvRequested;
    public event Action? OpenDataFolderRequested;
    public event Action<bool>? AutoStartToggled;
    public event Action? ExitRequested;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    public TrayIconManager()
    {
        _appIcon = CreateTrayIcon();

        var menu = new ContextMenuStrip
        {
            ShowImageMargin = false
        };

        var showItem = new ToolStripMenuItem("显示 / 隐藏主窗口");
        showItem.Click += (_, _) => ToggleMainWindowRequested?.Invoke();

        var alertHistoryItem = new ToolStripMenuItem("告警记录...");
        alertHistoryItem.Click += (_, _) => OpenAlertHistoryRequested?.Invoke();

        var settingsItem = new ToolStripMenuItem("告警与偏好设置...");
        settingsItem.Click += (_, _) => OpenSettingsRequested?.Invoke();

        var exportItem = new ToolStripMenuItem("导出当前日期 CSV...");
        exportItem.Click += (_, _) => ExportCsvRequested?.Invoke();

        _autoStartMenuItem = new ToolStripMenuItem("开机静默自启")
        {
            CheckOnClick = false
        };
        _autoStartMenuItem.Click += (_, _) => AutoStartToggled?.Invoke(!_autoStartMenuItem.Checked);

        var folderItem = new ToolStripMenuItem("打开数据目录");
        folderItem.Click += (_, _) => OpenDataFolderRequested?.Invoke();

        var exitItem = new ToolStripMenuItem("退出 NetFlowLite");
        exitItem.Click += (_, _) => ExitRequested?.Invoke();

        menu.Items.Add(showItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(alertHistoryItem);
        menu.Items.Add(settingsItem);
        menu.Items.Add(exportItem);
        menu.Items.Add(_autoStartMenuItem);
        menu.Items.Add(folderItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(exitItem);

        _notifyIcon = new NotifyIcon
        {
            Icon = _appIcon,
            Text = "NetFlowLite 流量监控",
            ContextMenuStrip = menu,
            Visible = true
        };

        _notifyIcon.MouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left)
            {
                ToggleMainWindowRequested?.Invoke();
            }
        };

        _notifyIcon.BalloonTipClicked += (_, _) =>
        {
            if (_lastBalloonIsAlert)
            {
                OpenAlertHistoryRequested?.Invoke();
            }
        };
    }

    public void UpdateSpeedTooltip(long upBps, long downBps, bool isRunning)
    {
        string text = isRunning
            ? $"NetFlowLite\n↑ {ByteFormatter.FormatCompactSpeed(upBps)}  ↓ {ByteFormatter.FormatCompactSpeed(downBps)}"
            : "NetFlowLite (未监控/需管理员)";

        // WinForms NotifyIcon.Text 最长限制 63 字符
        if (text.Length > 63)
            text = text.Substring(0, 63);

        // 内容未变化时跳过 Shell_NotifyIconW 跨进程 IPC 调用
        if (string.Equals(text, _lastTooltipText, StringComparison.Ordinal))
            return;

        _lastTooltipText = text;
        _notifyIcon.Text = text;
    }

    public void SyncAutoStartChecked(bool enabled)
    {
        _autoStartMenuItem.Checked = enabled;
    }

    public void ShowAlertBalloon(string title, string message, bool isWarning, bool isAlert = false)
    {
        _lastBalloonIsAlert = isAlert;
        _notifyIcon.ShowBalloonTip(
            4500,
            title,
            message,
            isWarning ? ToolTipIcon.Warning : ToolTipIcon.Info);
    }

    private static Icon CreateTrayIcon()
    {
        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);

            // 深蓝圆角底板
            using var bgBrush = new SolidBrush(Color.FromArgb(24, 30, 44));
            using var borderPen = new Pen(Color.FromArgb(62, 82, 118), 1.5f);
            using var path = CreateRoundedRect(new RectangleF(1.5f, 1.5f, 29f, 29f), 7f);
            g.FillPath(bgBrush, path);
            g.DrawPath(borderPen, path);

            // 左侧上行箭头（琥珀橙）
            using var upPen = new Pen(Color.FromArgb(245, 158, 11), 2.5f)
            {
                StartCap = LineCap.Round,
                EndCap = LineCap.Round,
                LineJoin = LineJoin.Round
            };
            g.DrawLine(upPen, 11f, 23f, 11f, 9f);
            g.DrawLines(upPen, new[] { new PointF(7.2f, 13f), new PointF(11f, 8.8f), new PointF(14.8f, 13f) });

            // 右侧下行箭头（青蓝）
            using var downPen = new Pen(Color.FromArgb(56, 189, 248), 2.5f)
            {
                StartCap = LineCap.Round,
                EndCap = LineCap.Round,
                LineJoin = LineJoin.Round
            };
            g.DrawLine(downPen, 21f, 9f, 21f, 23f);
            g.DrawLines(downPen, new[] { new PointF(17.2f, 19f), new PointF(21f, 23.2f), new PointF(24.8f, 19f) });
        }

        IntPtr hIcon = bmp.GetHicon();
        try
        {
            return (Icon)Icon.FromHandle(hIcon).Clone();
        }
        finally
        {
            DestroyIcon(hIcon);
        }
    }

    private static GraphicsPath CreateRoundedRect(RectangleF bounds, float radius)
    {
        float d = radius * 2f;
        var path = new GraphicsPath();
        path.AddArc(bounds.X, bounds.Y, d, d, 180, 90);
        path.AddArc(bounds.Right - d, bounds.Y, d, d, 270, 90);
        path.AddArc(bounds.Right - d, bounds.Bottom - d, d, d, 0, 90);
        path.AddArc(bounds.X, bounds.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    public void Dispose()
    {
        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
        _appIcon.Dispose();
    }
}
