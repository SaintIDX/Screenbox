using System.Drawing;
using System.Drawing.Imaging;

namespace ScreenBox.Helpers;

public static class ScreenshotHelper
{
    public static Bitmap CaptureScreen(int x, int y, int w, int h)
    {
        var bmp = new Bitmap(Math.Max(1, w), Math.Max(1, h), PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        g.CopyFromScreen(x, y, 0, 0, bmp.Size, CopyPixelOperation.SourceCopy);
        return bmp;
    }

    /// <summary>
    /// Capture via WGC when available and requested, otherwise fall back to GDI.
    /// </summary>
    public static async System.Threading.Tasks.Task<Bitmap> CaptureScreenAsync(
        int x, int y, int w, int h, bool useWgc)
    {
        if (useWgc && WgcCaptureHelper.IsSupported)
            return await WgcCaptureHelper.CaptureAsync(x, y, w, h);
        return CaptureScreen(x, y, w, h);
    }

    public static Bitmap ApplyTimestamp(Bitmap source)
    {
        var stamp = DateTime.Now.ToString("yyyy-MM-dd  HH:mm:ss");
        var result = new Bitmap(source);
        using var g = Graphics.FromImage(result);

        int fontSize = Math.Max(9, source.Height / 55);
        using var font = new Font("Consolas", fontSize, System.Drawing.FontStyle.Regular);
        var size = g.MeasureString(stamp, font);

        int margin = 10;
        int rx = margin - 3;
        int ry = source.Height - (int)size.Height - margin - 3;
        int rw = (int)size.Width + 10;
        int rh = (int)size.Height + 6;

        using var bgBrush = new SolidBrush(Color.FromArgb(160, 0, 0, 0));
        g.FillRectangle(bgBrush, rx, ry, rw, rh);

        using var textBrush = new SolidBrush(Color.FromArgb(230, 220, 220, 220));
        g.DrawString(stamp, font, textBrush, margin + 2, source.Height - (int)size.Height - margin);

        return result;
    }

    public static System.Windows.Media.Imaging.BitmapSource ToBitmapSource(Bitmap bitmap)
    {
        using var ms = new System.IO.MemoryStream();
        bitmap.Save(ms, ImageFormat.Png);
        ms.Seek(0, System.IO.SeekOrigin.Begin);
        var img = new System.Windows.Media.Imaging.BitmapImage();
        img.BeginInit();
        img.StreamSource = ms;
        img.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
        img.EndInit();
        img.Freeze();
        return img;
    }
}
