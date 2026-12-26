using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace LyricsStatus;

public sealed class AlphaImage : System.Windows.Controls.Image
{
    protected override HitTestResult? HitTestCore(PointHitTestParameters hitTestParameters)
    {
        if (Source is not BitmapSource bitmap || RenderSize.Width <= 0 || RenderSize.Height <= 0) return null;

        var point = hitTestParameters.HitPoint;
        var x = (int)(point.X * bitmap.PixelWidth / RenderSize.Width);
        var y = (int)(point.Y * bitmap.PixelHeight / RenderSize.Height);
        if (x < 0 || y < 0 || x >= bitmap.PixelWidth || y >= bitmap.PixelHeight) return null;

        var pixel = new byte[4];
        new FormatConvertedBitmap(bitmap, PixelFormats.Bgra32, null, 0)
            .CopyPixels(new Int32Rect(x, y, 1, 1), pixel, 4, 0);
        return pixel[3] > 20 ? new PointHitTestResult(this, point) : null;
    }
}
