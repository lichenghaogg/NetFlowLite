using System.Collections.Concurrent;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace NetFlowLite.Services;

/// <summary>
/// 提取可执行文件关联图标并缓存为跨线程安全的冻结 WPF ImageSource：
/// - 先查内存缓存（零 File.Exists 同步系统调用），命中立即返回；
/// - 未命中时立即返回默认图标并在后台线程池异步提取、负缓存并回调刷新，绝不阻塞 UI 线程；
/// - 限制缓存上限防止 7x24 长期运行无限增长。
/// </summary>
public sealed class IconService
{
    private const int MaxIconCacheSize = 512;

    private readonly ConcurrentDictionary<string, ImageSource> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _pendingPaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly ImageSource _defaultIcon;

    public ImageSource AppWindowIcon { get; }

    /// <summary>
    /// 当后台异步提取完成一个有效图标时触发（参数：可执行文件路径、冻结后的 ImageSource）。
    /// </summary>
    public event Action<string, ImageSource>? IconLoaded;

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern bool DeleteObject(IntPtr hObject);

    public IconService()
    {
        _defaultIcon = CreateFallbackIcon();
        AppWindowIcon = CreateAppWindowIcon();
    }

    public void ClearCache()
    {
        _cache.Clear();
    }

    public ImageSource GetIcon(string? executablePath)
    {
        if (string.IsNullOrWhiteSpace(executablePath))
            return _defaultIcon;

        // 严格先查内存缓存，彻底消除 UI 刷新路径上的 File.Exists 磁盘元数据系统调用
        if (_cache.TryGetValue(executablePath!, out var cached))
            return cached;

        ScheduleIconLoad(executablePath!);
        return _defaultIcon;
    }

    private void ScheduleIconLoad(string executablePath)
    {
        if (!_pendingPaths.TryAdd(executablePath, 0))
            return;

        ThreadPool.QueueUserWorkItem(static state =>
        {
            var (self, path) = ((IconService, string))state!;
            try
            {
                ImageSource extracted = self.ExtractIconFromDisk(path);

                if (self._cache.Count >= MaxIconCacheSize)
                {
                    self._cache.Clear();
                }

                self._cache[path] = extracted;

                if (!ReferenceEquals(extracted, self._defaultIcon))
                {
                    self.IconLoaded?.Invoke(path, extracted);
                }
            }
            finally
            {
                self._pendingPaths.TryRemove(path, out _);
            }
        }, (this, executablePath));
    }

    private ImageSource ExtractIconFromDisk(string path)
    {
        try
        {
            if (!File.Exists(path))
                return _defaultIcon;

            using Icon? icon = Icon.ExtractAssociatedIcon(path);
            if (icon == null)
                return _defaultIcon;

            using Bitmap bmp = icon.ToBitmap();
            IntPtr hBitmap = bmp.GetHbitmap();
            try
            {
                // 解码为 32x32 冻结位图，在 100%~200% DPI 下显示为 16x16 均保持整倍清晰缩放
                var source = Imaging.CreateBitmapSourceFromHBitmap(
                    hBitmap,
                    IntPtr.Zero,
                    Int32Rect.Empty,
                    BitmapSizeOptions.FromWidthAndHeight(32, 32));
                source.Freeze();
                return source;
            }
            finally
            {
                DeleteObject(hBitmap);
            }
        }
        catch
        {
            return _defaultIcon;
        }
    }

    private static ImageSource CreateFallbackIcon()
    {
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            var bg = new SolidColorBrush(System.Windows.Media.Color.FromRgb(46, 56, 72));
            var border = new System.Windows.Media.Pen(
                new SolidColorBrush(System.Windows.Media.Color.FromRgb(92, 112, 140)), 1.0);
            dc.DrawRoundedRectangle(bg, border, new Rect(1, 1, 18, 18), 4, 4);

            var dot = new SolidColorBrush(System.Windows.Media.Color.FromRgb(110, 200, 255));
            dc.DrawEllipse(dot, null, new System.Windows.Point(10, 10), 3.2, 3.2);
        }

        var rtb = new RenderTargetBitmap(20, 20, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(visual);
        rtb.Freeze();
        return rtb;
    }

    private static ImageSource CreateAppWindowIcon()
    {
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            var bg = new SolidColorBrush(System.Windows.Media.Color.FromRgb(20, 27, 42));
            var border = new System.Windows.Media.Pen(
                new SolidColorBrush(System.Windows.Media.Color.FromRgb(64, 86, 128)), 1.5);
            dc.DrawRoundedRectangle(bg, border, new Rect(1.5, 1.5, 29, 29), 7.5, 7.5);

            var upPen = new System.Windows.Media.Pen(
                new SolidColorBrush(System.Windows.Media.Color.FromRgb(245, 158, 11)), 2.4)
            {
                StartLineCap = PenLineCap.Round,
                EndLineCap = PenLineCap.Round,
                LineJoin = PenLineJoin.Round
            };
            dc.DrawLine(upPen, new System.Windows.Point(11.5, 23), new System.Windows.Point(11.5, 9.2));
            dc.DrawLine(upPen, new System.Windows.Point(7.6, 13.2), new System.Windows.Point(11.5, 9.2));
            dc.DrawLine(upPen, new System.Windows.Point(15.4, 13.2), new System.Windows.Point(11.5, 9.2));

            var downPen = new System.Windows.Media.Pen(
                new SolidColorBrush(System.Windows.Media.Color.FromRgb(56, 189, 248)), 2.4)
            {
                StartLineCap = PenLineCap.Round,
                EndLineCap = PenLineCap.Round,
                LineJoin = PenLineJoin.Round
            };
            dc.DrawLine(downPen, new System.Windows.Point(20.5, 9), new System.Windows.Point(20.5, 22.8));
            dc.DrawLine(downPen, new System.Windows.Point(16.6, 18.8), new System.Windows.Point(20.5, 22.8));
            dc.DrawLine(downPen, new System.Windows.Point(24.4, 18.8), new System.Windows.Point(20.5, 22.8));
        }

        var rtb = new RenderTargetBitmap(32, 32, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(visual);
        rtb.Freeze();
        return rtb;
    }
}
