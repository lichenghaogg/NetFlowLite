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
/// 提取可执行文件关联图标并缓存为跨线程安全的冻结 WPF ImageSource。
/// </summary>
public sealed class IconService
{
    private readonly ConcurrentDictionary<string, ImageSource> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ImageSource _defaultIcon;

    public ImageSource AppWindowIcon { get; }

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern bool DeleteObject(IntPtr hObject);

    public IconService()
    {
        _defaultIcon = CreateFallbackIcon();
        AppWindowIcon = CreateAppWindowIcon();
    }

    public ImageSource GetIcon(string? executablePath)
    {
        if (string.IsNullOrWhiteSpace(executablePath) || !File.Exists(executablePath))
            return _defaultIcon;

        return _cache.GetOrAdd(executablePath!, path =>
        {
            try
            {
                using Icon? icon = Icon.ExtractAssociatedIcon(path);
                if (icon == null)
                    return _defaultIcon;

                using Bitmap bmp = icon.ToBitmap();
                IntPtr hBitmap = bmp.GetHbitmap();
                try
                {
                    var source = Imaging.CreateBitmapSourceFromHBitmap(
                        hBitmap,
                        IntPtr.Zero,
                        Int32Rect.Empty,
                        BitmapSizeOptions.FromWidthAndHeight(20, 20));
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
        });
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
