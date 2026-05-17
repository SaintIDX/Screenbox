using System.Runtime.InteropServices;

namespace ScreenBox.Helpers;

public static class AutoSnapHelper
{
    [DllImport("user32.dll")]
    private static extern IntPtr WindowFromPoint(POINT pt);

    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr hwnd, uint gaFlags);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hwnd, out RECT lpRect);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    private const uint GA_ROOT = 2;

    public record WindowBounds(int X, int Y, int W, int H);

    public static WindowBounds? GetWindowUnderCursor()
    {
        var cursorPos = System.Windows.Forms.Cursor.Position;
        var pt = new POINT { X = cursorPos.X, Y = cursorPos.Y };
        var hwnd = WindowFromPoint(pt);
        if (hwnd == IntPtr.Zero) return null;

        var root = GetAncestor(hwnd, GA_ROOT);
        if (root == IntPtr.Zero) root = hwnd;

        if (!GetWindowRect(root, out var rect)) return null;
        return new WindowBounds(
            rect.Left, rect.Top,
            rect.Right - rect.Left,
            rect.Bottom - rect.Top);
    }
}
