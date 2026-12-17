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

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern bool DeleteObject(IntPtr hObject);

    public IconService()
    {
        _defaultIcon = CreateFallbackIcon();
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
}
