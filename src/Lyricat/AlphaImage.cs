using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace LyricsStatus;

public sealed class AlphaImage : System.Windows.Controls.Image
{
    BitmapSource? _read;
    byte[] _pixels = [];

    protected override HitTestResult? HitTestCore(PointHitTestParameters hitTestParameters)
    {
        if (Source is not BitmapSource bitmap || RenderSize.Width <= 0 || RenderSize.Height <= 0) return null;

        var point = hitTestParameters.HitPoint;
        var x = (int)(point.X * bitmap.PixelWidth / RenderSize.Width);
        var y = (int)(point.Y * bitmap.PixelHeight / RenderSize.Height);
        if (x < 0 || y < 0 || x >= bitmap.PixelWidth || y >= bitmap.PixelHeight) return null;

        if (!ReferenceEquals(bitmap, _read))
        {
            var bgra = new FormatConvertedBitmap(bitmap, PixelFormats.Bgra32, null, 0);
            _pixels = new byte[bitmap.PixelWidth * bitmap.PixelHeight * 4];
            bgra.CopyPixels(_pixels, bitmap.PixelWidth * 4, 0);
            _read = bitmap;
        }
        return _pixels[(y * bitmap.PixelWidth + x) * 4 + 3] > 20 ? new PointHitTestResult(this, point) : null;
    }
}
