using System.Text.RegularExpressions;

namespace ScreenBox.Helpers;

public static class FileHelper
{
    private static readonly HashSet<string> AllowedExtensions =
        new(StringComparer.OrdinalIgnoreCase) { ".png", ".jpg", ".jpeg", ".bmp", ".webp" };

    public static bool IsAllowedImageFile(string path) =>
        AllowedExtensions.Contains(Path.GetExtension(path));

    public static string SanitizeFilename(string name)
    {
        var clean = Regex.Replace(name, @"[/\\:*?""<>|]", "_").Trim(' ', '.');
        if (clean.Length > 120) clean = clean[..120];
        return string.IsNullOrWhiteSpace(clean) ? "captures" : clean;
    }

    public static void SecureDelete(string path)
    {
        try
        {
            if (!File.Exists(path)) return;
            var info = new FileInfo(path);
            long len = info.Length;
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Write))
            {
                var zeros = new byte[4096];
                long written = 0;
                while (written < len)
                {
                    int chunk = (int)Math.Min(zeros.Length, len - written);
                    fs.Write(zeros, 0, chunk);
                    written += chunk;
                }
            }
            File.Delete(path);
        }
        catch { }
    }

    public static string DefaultExportDir() =>
        Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
}
