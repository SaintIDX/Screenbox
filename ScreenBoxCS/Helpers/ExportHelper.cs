using System.Drawing;
using System.Drawing.Imaging;
using ScreenBox.Models;
using PdfSharp.Drawing;
using PdfSharp.Pdf;

namespace ScreenBox.Helpers;

public static class ExportHelper
{
    // Returns the PDF file path (pdf) or the export directory (images).
    public static string ExportImages(IReadOnlyList<CaptureEntry> entries, string dir, string format, int quality)
    {
        Directory.CreateDirectory(dir);
        if (format == "pdf")
            return ExportPdf(entries, dir);

        foreach (var (entry, i) in entries.Select((e, i) => (e, i)))
        {
            var name = FileHelper.SanitizeFilename(
                $"screenbox_{entry.Timestamp:yyyyMMdd_HHmmss}_{i + 1}");
            var ext = format == "jpeg" ? "jpg" : format;
            var path = Path.Combine(dir, $"{name}.{ext}");
            SaveImage(entry.Image, path, format, quality);
        }
        return dir;
    }

    public static void SaveImage(Bitmap bmp, string path, string format, int quality)
    {
        switch (format.ToLowerInvariant())
        {
            case "jpeg":
            case "jpg":
                var jpegEncoder = GetEncoder(ImageFormat.Jpeg);
                if (jpegEncoder != null)
                {
                    var encoderParams = new EncoderParameters(1);
                    encoderParams.Param[0] = new EncoderParameter(
                        System.Drawing.Imaging.Encoder.Quality, (long)quality);
                    bmp.Save(path, jpegEncoder, encoderParams);
                }
                else bmp.Save(path, ImageFormat.Jpeg);
                break;
            default:
                bmp.Save(path, ImageFormat.Png);
                break;
        }
    }

    private static string ExportPdf(IReadOnlyList<CaptureEntry> entries, string dir)
    {
        var name = FileHelper.SanitizeFilename(
            $"screenbox_{DateTime.Now:yyyyMMdd_HHmmss}");
        var path = Path.Combine(dir, $"{name}.pdf");

        var doc = new PdfDocument();
        doc.Info.Title = "ScreenBox Export";

        foreach (var entry in entries)
        {
            using var ms = new MemoryStream();
            entry.Image.Save(ms, ImageFormat.Png);
            ms.Seek(0, SeekOrigin.Begin);

            float dpiX = entry.Image.HorizontalResolution > 0 ? entry.Image.HorizontalResolution : 96f;
            float dpiY = entry.Image.VerticalResolution > 0 ? entry.Image.VerticalResolution : 96f;

            var page = doc.AddPage();
            page.Width = XUnit.FromPoint(entry.Image.Width * 72.0 / dpiX);
            page.Height = XUnit.FromPoint(entry.Image.Height * 72.0 / dpiY);

            using var gfx = XGraphics.FromPdfPage(page);
            using var xImg = XImage.FromStream(ms);
            gfx.DrawImage(xImg, 0, 0, page.Width, page.Height);
        }

        doc.Save(path);
        return path;
    }

    private static ImageCodecInfo? GetEncoder(ImageFormat format) =>
        ImageCodecInfo.GetImageEncoders().FirstOrDefault(c => c.FormatID == format.Guid);
}
