using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using ScreenBox.Helpers;
using ScreenBox.Models;
using WinForms = System.Windows.Forms;

namespace ScreenBox;

public partial class MainWindow : Window
{
    private Settings _settings = Settings.Load();
    private readonly CaptureBuffer _buffer = new();
    private bool _capturing;
    private double _zoomLevel = 1.0;
    private System.Windows.Point? _dragStart;

    private readonly DispatcherTimer _autoClearTimer = new();
    private readonly DispatcherTimer _intervalTimer = new();
    private readonly DispatcherTimer _toastTimer = new();

    private WinForms.NotifyIcon? _trayIcon;
    private bool _isHiddenToTray;
    private CaptureEntry? _displayedEntry;

    // WM constants
    private const int WM_NCHITTEST     = 0x0084;
    private const int WM_GETMINMAXINFO = 0x0024;
    private const int WM_HOTKEY        = 0x0312;
    private const int HTLEFT = 10, HTRIGHT = 11, HTTOP = 12;
    private const int HTTOPLEFT = 13, HTTOPRIGHT = 14;
    private const int HTBOTTOM = 15, HTBOTTOMLEFT = 16, HTBOTTOMRIGHT = 17;

    // Global hotkey: Ctrl+Shift+X
    private const int  HOTKEY_CAPTURE_ID = 100;
    private const uint MOD_CONTROL = 0x0002, MOD_SHIFT = 0x0004;
    private const uint VK_X = 0x58;

    [DllImport("user32.dll")] private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);
    [DllImport("user32.dll")] private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    // WinEvent hook for AutoSnap
    private delegate void WinEventDelegate(IntPtr hook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint thread, uint time);
    [DllImport("user32.dll")] private static extern IntPtr SetWinEventHook(uint eventMin, uint eventMax, IntPtr hmodWinEventProc, WinEventDelegate lpfnWinEventProc, uint idProcess, uint idThread, uint dwFlags);
    [DllImport("user32.dll")] private static extern bool UnhookWinEvent(IntPtr hWinEventHook);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out RECTNATIVE lpRect);

    private const uint EVENT_SYSTEM_FOREGROUND = 0x0003;
    private const uint WINEVENT_OUTOFCONTEXT   = 0x0000;
    private IntPtr            _winEventHook = IntPtr.Zero;
    private WinEventDelegate? _winEventProc;

    [StructLayout(LayoutKind.Sequential)] private struct MINMAXINFO { public PTMM ptReserved, ptMaxSize, ptMaxPosition, ptMinTrackSize, ptMaxTrackSize; }
    [StructLayout(LayoutKind.Sequential)] private struct PTMM       { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct RECTNATIVE  { public int Left, Top, Right, Bottom; }

    public MainWindow()
    {
        InitializeComponent();
        ApplySettings();
        SetupTray();
        SetupTimers();

        Left   = _settings.WindowX;
        Top    = _settings.WindowY;
        Width  = _settings.WindowW;
        Height = _settings.WindowH;

        Loaded += (_, _) =>
        {
            UpdateLockVisual();
            AutoExportIndicator.Visibility = _settings.AutoExport ? Visibility.Visible : Visibility.Collapsed;
            ThumbnailStrip.Visibility = _settings.ShowThumbnailStrip ? Visibility.Visible : Visibility.Collapsed;
        };
    }

    // ── Window chrome ────────────────────────────────────────────────────────

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var source = HwndSource.FromHwnd(new WindowInteropHelper(this).Handle);
        source?.AddHook(WndProc);

        if (_settings.GlobalHotkey)
            RegisterHotKey(new WindowInteropHelper(this).Handle, HOTKEY_CAPTURE_ID, MOD_CONTROL | MOD_SHIFT, VK_X);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_GETMINMAXINFO)
        {
            var src = PresentationSource.FromVisual(this);
            if (src != null)
            {
                var mmi = Marshal.PtrToStructure<MINMAXINFO>(lParam);
                double sx = src.CompositionTarget.TransformToDevice.M11;
                double sy = src.CompositionTarget.TransformToDevice.M22;
                mmi.ptMinTrackSize.X = (int)(MinWidth * sx);
                mmi.ptMinTrackSize.Y = (int)(MinHeight * sy);
                Marshal.StructureToPtr(mmi, lParam, true);
                handled = true;
            }
            return IntPtr.Zero;
        }

        if (msg == WM_HOTKEY && wParam.ToInt32() == HOTKEY_CAPTURE_ID)
        {
            Dispatcher.Invoke(Capture);
            handled = true;
            return IntPtr.Zero;
        }

        if (msg == WM_NCHITTEST && !_settings.Lock)
        {
            int raw = lParam.ToInt32();
            int sx  = (short)(raw & 0xFFFF);
            int sy  = (short)((raw >> 16) & 0xFFFF);
            var client = PointFromScreen(new System.Windows.Point(sx, sy));
            double edge = 8, w = ActualWidth, h = ActualHeight;

            bool left = client.X < edge, right  = client.X > w - edge;
            bool top  = client.Y < edge, bottom = client.Y > h - edge;

            if (top && left)    { handled = true; return (IntPtr)HTTOPLEFT; }
            if (top && right)   { handled = true; return (IntPtr)HTTOPRIGHT; }
            if (bottom && left) { handled = true; return (IntPtr)HTBOTTOMLEFT; }
            if (bottom && right){ handled = true; return (IntPtr)HTBOTTOMRIGHT; }
            if (left)   { handled = true; return (IntPtr)HTLEFT; }
            if (right)  { handled = true; return (IntPtr)HTRIGHT; }
            if (top)    { handled = true; return (IntPtr)HTTOP; }
            if (bottom) { handled = true; return (IntPtr)HTBOTTOM; }
        }
        return IntPtr.Zero;
    }

    private void Grip_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed && !_settings.Lock) DragMove();
    }

    protected override void OnLocationChanged(EventArgs e)         { base.OnLocationChanged(e); _settings.WindowX = Left; _settings.WindowY = Top; }
    protected override void OnRenderSizeChanged(SizeChangedInfo i) { base.OnRenderSizeChanged(i); _settings.WindowW = ActualWidth; _settings.WindowH = ActualHeight; }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        e.Cancel = true;
        HideToTray();
    }

    // OnClosed is unreachable because OnClosing always cancels.
    // Cleanup is done explicitly in AppShutdown().

    private void AppShutdown()
    {
        UnregisterHotKey(new WindowInteropHelper(this).Handle, HOTKEY_CAPTURE_ID);
        StopAutoSnapHook();
        _settings.Save();
        if (_trayIcon != null) { _trayIcon.Visible = false; _trayIcon.Dispose(); }
        _buffer.Clear();
        Application.Current.Shutdown();
    }

    // ── Tray ─────────────────────────────────────────────────────────────────

    private void SetupTray()
    {
        _trayIcon = new WinForms.NotifyIcon { Text = "ScreenBox v1", Visible = true };
        var iconPath = Path.Combine(AppContext.BaseDirectory, "assets", "screenbox.ico");
        _trayIcon.Icon = File.Exists(iconPath)
            ? new System.Drawing.Icon(iconPath)
            : WinForms.SystemIcons.Application;
        var menu = new WinForms.ContextMenuStrip();
        menu.Items.Add("Näytä",  null, (_, _) => ShowFromTray());
        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add("Sulje",  null, (_, _) => Dispatcher.Invoke(AppShutdown));
        _trayIcon.ContextMenuStrip = menu;
        _trayIcon.DoubleClick += (_, _) => ShowFromTray();
    }

    private void HideToTray()   { _isHiddenToTray = true; Hide(); _settings.Save(); }
    private void ShowFromTray() => Dispatcher.Invoke(() => { Show(); WindowState = WindowState.Normal; Activate(); _isHiddenToTray = false; });

    // ── Timers ────────────────────────────────────────────────────────────────

    private void SetupTimers()
    {
        _intervalTimer.Tick += (_, _) => IntervalTick();
        _toastTimer.Interval = TimeSpan.FromSeconds(3);
        _toastTimer.Tick += (_, _) => { ToastBorder.Visibility = Visibility.Collapsed; _toastTimer.Stop(); };
        _autoClearTimer.Tick += async (_, _) =>
        {
            await _buffer.ClearAsync();
            _displayedEntry = null;
            ResetZoom();
            UpdateUI();
        };
    }

    private void ApplySettings()
    {
        if (_settings.AutoSnap) StartAutoSnapHook();
        else StopAutoSnapHook();

        _autoClearTimer.Stop();
        if (_settings.AutoClearMinutes > 0)
        {
            _autoClearTimer.Interval = TimeSpan.FromMinutes(_settings.AutoClearMinutes);
            _autoClearTimer.Start();
        }

        if (_intervalTimer.IsEnabled)
        {
            _intervalTimer.Stop();
            _intervalTimer.Interval = TimeSpan.FromSeconds(Math.Max(1, _settings.IntervalSecs));
            _intervalTimer.Start();
        }

        if (IsLoaded)
        {
            AutoExportIndicator.Visibility = _settings.AutoExport ? Visibility.Visible : Visibility.Collapsed;
            ThumbnailStrip.Visibility = _settings.ShowThumbnailStrip ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    // ── AutoSnap — WinEventHook (0% CPU idle) ─────────────────────────────────

    private void StartAutoSnapHook()
    {
        if (_winEventHook != IntPtr.Zero) return;
        _winEventProc = OnWinEvent;
        _winEventHook = SetWinEventHook(
            EVENT_SYSTEM_FOREGROUND, EVENT_SYSTEM_FOREGROUND,
            IntPtr.Zero, _winEventProc, 0, 0, WINEVENT_OUTOFCONTEXT);
    }

    private void StopAutoSnapHook()
    {
        if (_winEventHook == IntPtr.Zero) return;
        UnhookWinEvent(_winEventHook);
        _winEventHook = IntPtr.Zero;
    }

    private void OnWinEvent(IntPtr hook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint thread, uint time)
    {
        if (!_settings.AutoSnap || _settings.Lock || hwnd == IntPtr.Zero) return;
        if (!GetWindowRect(hwnd, out var rect)) return;

        Dispatcher.Invoke(() =>
        {
            if (hwnd == new WindowInteropHelper(this).Handle) return;
            var src = PresentationSource.FromVisual(this);
            if (src == null) return;
            double sx = src.CompositionTarget.TransformToDevice.M11;
            double sy = src.CompositionTarget.TransformToDevice.M22;
            Left   = rect.Left / sx;
            Top    = rect.Top  / sy;
            Width  = (rect.Right  - rect.Left) / sx;
            Height = (rect.Bottom - rect.Top)  / sy;
        });
    }

    // ── DPI helper ───────────────────────────────────────────────────────────

    private (double sx, double sy) GetDpiScale()
    {
        var src = PresentationSource.FromVisual(this);
        if (src == null) return (1, 1);
        return (src.CompositionTarget.TransformToDevice.M11,
                src.CompositionTarget.TransformToDevice.M22);
    }

    // ── Capture ───────────────────────────────────────────────────────────────

    private void BtnCapture_Click(object sender, RoutedEventArgs e) => Capture();

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        switch (e.Key)
        {
            case Key.C when Keyboard.Modifiers == ModifierKeys.Control:
                CopyToClipboard(); break;
            case Key.V when Keyboard.Modifiers == ModifierKeys.Control:
                if (_settings.ClipboardImport) ImportFromClipboard(); break;
            case Key.C when Keyboard.Modifiers == ModifierKeys.None:
                Capture(); break;
            case Key.F2:
                if (_settings.AllowImageNaming) RenameCurrentImage(); break;
            case Key.Delete when Keyboard.Modifiers == ModifierKeys.None:
                DeleteCurrent(); break;
            case Key.Left  when Keyboard.Modifiers == ModifierKeys.None:
                _buffer.GoPrev(); ResetZoom(); UpdateUI(); break;
            case Key.Right when Keyboard.Modifiers == ModifierKeys.None:
                _buffer.GoNext(); ResetZoom(); UpdateUI(); break;
            case Key.D0    when Keyboard.Modifiers == ModifierKeys.Control:
                ResetZoom(); break;
            case Key.Escape:
                HideToTray(); break;
        }
    }

    private void Capture()
    {
        if (_capturing) return;

        bool full = _buffer.Count >= _settings.MaxImages || _buffer.TotalMb >= _settings.MaxMb;
        if (full)
        {
            switch (_settings.BufferFull)
            {
                case "stop":
                    Toast("Puskuri täynnä — tyhjennä ennen uutta kaappausta");
                    return;
                case "ring":
                    _buffer.RemoveFirst();
                    break;
                default:
                    if (MessageBox.Show(
                            $"Puskuri täynnä ({_buffer.Count} kuvaa, {_buffer.TotalMb:F1} MB).\nPoista vanhin?",
                            "ScreenBox", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                        return;
                    _buffer.RemoveFirst();
                    break;
            }
        }
        DoCapture();
    }

    private async void DoCapture()
    {
        _capturing = true;
        Bitmap? bmp = null;
        try
        {
            var (dsx, dsy) = GetDpiScale();
            int x = (int)(Left * dsx), y = (int)(Top * dsy);
            int w = (int)(ActualWidth * dsx), h = (int)(ActualHeight * dsy);

            Hide();
            await Task.Delay(80);

            bmp = await ScreenshotHelper.CaptureScreenAsync(x, y, w, h, _settings.UseWgcCapture);
            if (_settings.TimestampOverlay)
            {
                var stamped = ScreenshotHelper.ApplyTimestamp(bmp);
                bmp.Dispose();
                bmp = stamped;
            }

            var entry = new CaptureEntry(bmp, DateTime.Now);
            bmp = null;
            _buffer.Add(entry);

            if (_settings.AutoExport) AutoExportEntry(entry);
        }
        catch (Exception ex)
        {
            bmp?.Dispose();
            Toast($"Kaappaus epäonnistui: {ex.Message}");
        }
        finally
        {
            Show();
            Activate();
            _capturing = false;
            ResetZoom();
            UpdateUI();
        }
    }

    // ── Interval capture ──────────────────────────────────────────────────────

    private void StartInterval()
    {
        _intervalTimer.Interval = TimeSpan.FromSeconds(Math.Max(1, _settings.IntervalSecs));
        _intervalTimer.Start();
        IntervalIndicator.Visibility = Visibility.Visible;
        Toast($"Autokaappaus käynnissä — {_settings.IntervalSecs}s välein");
    }

    private void StopInterval()
    {
        _intervalTimer.Stop();
        IntervalIndicator.Visibility = Visibility.Collapsed;
        Toast("Autokaappaus pysäytetty");
    }

    private async void IntervalTick()
    {
        if (_capturing) return;

        bool full = _buffer.Count >= _settings.MaxImages || _buffer.TotalMb >= _settings.MaxMb;
        if (full)
        {
            if (_settings.IntervalFull == "stop") { StopInterval(); Toast("⏹ Autokaappaus päättyi — puskuri täynnä"); return; }
            _buffer.RemoveFirst();
        }

        _capturing = true;
        Bitmap? bmp = null;
        try
        {
            var (dsx, dsy) = GetDpiScale();
            int x = (int)(Left * dsx), y = (int)(Top * dsy);
            int w = (int)(ActualWidth * dsx), h = (int)(ActualHeight * dsy);

            Hide();
            await Task.Delay(80);

            bmp = await ScreenshotHelper.CaptureScreenAsync(x, y, w, h, _settings.UseWgcCapture);
            if (_settings.TimestampOverlay)
            {
                var stamped = ScreenshotHelper.ApplyTimestamp(bmp);
                bmp.Dispose();
                bmp = stamped;
            }

            var entry = new CaptureEntry(bmp, DateTime.Now);
            bmp = null;
            _buffer.Add(entry);

            if (_settings.AutoExport) AutoExportEntry(entry);
        }
        catch (Exception ex) { bmp?.Dispose(); Toast($"Kaappaus epäonnistui: {ex.Message}"); }
        finally { Show(); _capturing = false; UpdateUI(); }
    }

    // ── Auto-export ───────────────────────────────────────────────────────────

    private void AutoExportEntry(CaptureEntry entry)
    {
        var dir = string.IsNullOrWhiteSpace(_settings.AutoExportDir)
            ? FileHelper.DefaultExportDir() : _settings.AutoExportDir;
        var fmt  = _settings.ExportFormat == "pdf" ? "png" : _settings.ExportFormat;
        var qual = _settings.Quality;
        var ts   = entry.Timestamp;

        // Clone bitmap to avoid race condition if buffer disposes the entry
        Bitmap clone;
        try { clone = (Bitmap)entry.Image.Clone(); }
        catch { return; }

        _ = Task.Run(() =>
        {
            try
            {
                Directory.CreateDirectory(dir);
                var name = FileHelper.SanitizeFilename($"screenbox_{ts:yyyyMMdd_HHmmss}");
                var ext  = fmt == "jpeg" ? "jpg" : fmt;
                ExportHelper.SaveImage(clone, Path.Combine(dir, $"{name}.{ext}"), fmt, qual);
            }
            catch { }
            finally { clone.Dispose(); }
        });
    }

    // ── Clipboard ─────────────────────────────────────────────────────────────

    private void BtnCopy_Click(object sender, RoutedEventArgs e) => CopyToClipboard();

    private void CopyToClipboard()
    {
        var current = _buffer.Current;
        if (current == null) { Toast("Ei kuvaa kopioitavaksi"); return; }
        try
        {
            Clipboard.SetImage(ScreenshotHelper.ToBitmapSource(current.Image));
            Toast("Kuva kopioitu leikepöydälle");
        }
        catch (Exception ex) { Toast($"Leikepöytä-virhe: {ex.Message}"); }
    }

    private void ImportFromClipboard()
    {
        try
        {
            if (Clipboard.ContainsImage())
            {
                var bs = Clipboard.GetImage();
                if (bs == null) { Toast("Leikepöydällä ei kuvaa"); return; }
                var bmp = BitmapSourceToBitmap(bs);
                _buffer.Add(new CaptureEntry(bmp, DateTime.Now));
                ResetZoom(); UpdateUI();
                Toast("Kuva tuotu leikepöydältä");
            }
            else if (Clipboard.ContainsFileDropList())
            {
                var paths = Clipboard.GetFileDropList().Cast<string>().ToArray();
                LoadPaths(paths);
            }
            else
            {
                Toast("Leikepöydällä ei tuettua sisältöä");
            }
        }
        catch (Exception ex) { Toast($"Leikepöytä-virhe: {ex.Message}"); }
    }

    private static Bitmap BitmapSourceToBitmap(BitmapSource bs)
    {
        var bmp = new Bitmap(bs.PixelWidth, bs.PixelHeight,
            System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        var bmpData = bmp.LockBits(
            new System.Drawing.Rectangle(0, 0, bmp.Width, bmp.Height),
            System.Drawing.Imaging.ImageLockMode.WriteOnly,
            System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        bs.CopyPixels(System.Windows.Int32Rect.Empty, bmpData.Scan0,
            bmpData.Stride * bmp.Height, bmpData.Stride);
        bmp.UnlockBits(bmpData);
        return bmp;
    }

    // ── Image naming ──────────────────────────────────────────────────────────

    private void RenameCurrentImage()
    {
        var current = _buffer.Current;
        if (current == null) { Toast("Ei kuvaa nimettäväksi"); return; }

        var dlg = new RenameDialog(current.Label) { Owner = this };
        if (dlg.ShowDialog() == true)
        {
            current.Label = dlg.NewName;
            UpdateUI();
        }
    }

    // ── Zoom ──────────────────────────────────────────────────────────────────

    private void CaptureArea_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (_buffer.Current == null) return;
        _zoomLevel = Math.Clamp(_zoomLevel + (e.Delta > 0 ? 0.15 : -0.15), 0.2, 5.0);
        ApplyZoom();
        e.Handled = true;
    }

    private void ApplyZoom()
    {
        ImageScale.ScaleX = _zoomLevel;
        ImageScale.ScaleY = _zoomLevel;
        if (Math.Abs(_zoomLevel - 1.0) < 0.01)
            ZoomIndicator.Visibility = Visibility.Collapsed;
        else
        {
            TxtZoom.Text = $"{_zoomLevel * 100:F0}%";
            ZoomIndicator.Visibility = Visibility.Visible;
        }
    }

    private void ResetZoom() { _zoomLevel = 1.0; ApplyZoom(); }

    // ── Right-click context menu ──────────────────────────────────────────────

    private void CaptureArea_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        var current = _buffer.Current;
        var menu = new ContextMenu();

        var copy = new MenuItem { Header = "Kopioi leikepöydälle", IsEnabled = current != null };
        copy.Click += (_, _) => CopyToClipboard();
        menu.Items.Add(copy);

        var del = new MenuItem { Header = "Poista kuva  [Del]", IsEnabled = current != null };
        del.Click += (_, _) => DeleteCurrent();
        menu.Items.Add(del);

        var export = new MenuItem { Header = "Vie tämä kuva…", IsEnabled = current != null };
        export.Click += (_, _) => ExportCurrent();
        menu.Items.Add(export);

        if (_settings.AllowImageNaming)
        {
            menu.Items.Add(new Separator());
            var rename = new MenuItem { Header = "Nimeä uudelleen  [F2]", IsEnabled = current != null };
            rename.Click += (_, _) => RenameCurrentImage();
            menu.Items.Add(rename);
        }

        menu.PlacementTarget = CaptureArea;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint;
        menu.IsOpen = true;
        e.Handled = true;
    }

    // ── Drag image out ────────────────────────────────────────────────────────

    private void CaptureArea_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _dragStart = e.GetPosition(CaptureArea);
    }

    private void CaptureArea_MouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || _dragStart == null) return;
        var current = _buffer.Current;
        if (current == null) { _dragStart = null; return; }

        var pos = e.GetPosition(CaptureArea);
        double dx = pos.X - _dragStart.Value.X;
        double dy = pos.Y - _dragStart.Value.Y;
        if (Math.Sqrt(dx * dx + dy * dy) < 8) return;  // minimum drag threshold

        _dragStart = null;

        // Write to temp file and drag with FileDrop
        try
        {
            var tmp = Path.Combine(Path.GetTempPath(),
                $"screenbox_{current.Timestamp:yyyyMMdd_HHmmss}.png");
            ExportHelper.SaveImage(current.Image, tmp, "png", 100);

            var data = new DataObject(DataFormats.FileDrop, new[] { tmp });
            DragDrop.DoDragDrop(CaptureArea, data, DragDropEffects.Copy);
        }
        catch (Exception ex) { Toast($"Drag-virhe: {ex.Message}"); }
    }

    // ── Import / Drop ─────────────────────────────────────────────────────────

    private void BtnImport_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Multiselect = true, Filter = "Kuvat|*.png;*.jpg;*.jpeg;*.bmp;*.webp|Kaikki|*.*" };
        if (dlg.ShowDialog() == true) LoadPaths(dlg.FileNames);
    }

    private void CaptureArea_DragEnter(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop)) { e.Effects = DragDropEffects.Copy; DropOverlay.Visibility = Visibility.Visible; }
        else e.Effects = DragDropEffects.None;
    }
    private void CaptureArea_DragLeave(object sender, DragEventArgs e) => DropOverlay.Visibility = Visibility.Collapsed;
    private void CaptureArea_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }
    private void CaptureArea_Drop(object sender, DragEventArgs e)
    {
        DropOverlay.Visibility = Visibility.Collapsed;
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        LoadPaths((string[])e.Data.GetData(DataFormats.FileDrop));
    }

    private void LoadPaths(string[] paths)
    {
        int loaded = 0, skipped = 0;
        foreach (var path in paths)
        {
            if (!FileHelper.IsAllowedImageFile(path)) { skipped++; continue; }
            if (_buffer.Count >= _settings.MaxImages || _buffer.TotalMb >= _settings.MaxMb) break;
            try { _buffer.Add(new CaptureEntry(new Bitmap(path), File.GetCreationTime(path))); loaded++; }
            catch { skipped++; }
        }
        ResetZoom();
        UpdateUI();
        Toast($"Tuotu {loaded} kuvaa" + (skipped > 0 ? $" ({skipped} ohitettu)" : ""));
    }

    // ── Navigation ────────────────────────────────────────────────────────────

    private void BtnPrev_Click(object sender, RoutedEventArgs e) { _buffer.GoPrev(); ResetZoom(); UpdateUI(); }
    private void BtnNext_Click(object sender, RoutedEventArgs e) { _buffer.GoNext(); ResetZoom(); UpdateUI(); }

    // ── Menu ──────────────────────────────────────────────────────────────────

    private void BtnMenu_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { IsOpen = false };
        menu.Items.Add(MakeMenuItem("Preset A tallenna", () => SavePreset('A')));
        menu.Items.Add(MakeMenuItem("Preset A lataa",    () => LoadPreset('A')));
        menu.Items.Add(MakeMenuItem("Preset B tallenna", () => SavePreset('B')));
        menu.Items.Add(MakeMenuItem("Preset B lataa",    () => LoadPreset('B')));
        menu.Items.Add(new Separator());
        menu.Items.Add(MakeMenuItem(_settings.Lock ? "🔒 Lukitus: päällä" : "🔓 Lukitus: pois", ToggleLock));
        menu.Items.Add(MakeMenuItem("Palauta oletuskoko", ResetSize));
        menu.Items.Add(MakeMenuItem(_settings.AutoSnap ? "AutoSnap: päällä" : "AutoSnap: pois", ToggleAutoSnap));
        menu.Items.Add(new Separator());
        menu.Items.Add(MakeMenuItem("Asetukset...", OpenSettings));
        menu.Items.Add(new Separator());
        menu.Items.Add(MakeMenuItem("Vie kuvat...", ExportImages));
        menu.Items.Add(MakeMenuItem("Vie nykyinen kuva...", ExportCurrent));
        menu.Items.Add(MakeMenuItem("Kopioi leikepöydälle  [Ctrl+C]", CopyToClipboard));
        menu.Items.Add(MakeMenuItem("Poista nykyinen  [Del]", DeleteCurrent));
        menu.Items.Add(MakeMenuItem("Tyhjennä puskuri", ClearBuffer));
        menu.Items.Add(new Separator());
        menu.Items.Add(MakeMenuItem(
            _intervalTimer.IsEnabled ? "⏹ Pysäytä autokaappaus" : "▶ Käynnistä autokaappaus",
            ToggleInterval));
        menu.Items.Add(new Separator());
        menu.Items.Add(MakeMenuItem("Panic — tyhjennä ja piilota", Panic));
        menu.Items.Add(MakeMenuItem("Piilota  [Esc]", HideToTray));
        menu.Items.Add(MakeMenuItem("Sulje", AppShutdown));

        menu.PlacementTarget = BtnMenu;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    private static MenuItem MakeMenuItem(string header, Action action)
    {
        var item = new MenuItem { Header = header };
        item.Click += (_, _) => action();
        return item;
    }

    private void ToggleLock()     { _settings.Lock = !_settings.Lock; UpdateLockVisual(); Toast(_settings.Lock ? "Ikkuna lukittu" : "Ikkuna vapautettu"); }
    private void ResetSize()      { Width = 420; Height = 360; }
    private void ToggleAutoSnap() { _settings.AutoSnap = !_settings.AutoSnap; ApplySettings(); Toast(_settings.AutoSnap ? "AutoSnap päällä" : "AutoSnap pois"); }
    private void ToggleInterval() { if (_intervalTimer.IsEnabled) StopInterval(); else StartInterval(); }
    private void ClearBuffer()    { _buffer.Clear(); _displayedEntry = null; ResetZoom(); UpdateUI(); Toast("Puskuri tyhjennetty"); }

    private void DeleteCurrent()
    {
        int idx = _buffer.CurrentIndex - 1;
        if (idx < 0) return;
        _buffer.Remove(idx);
        _displayedEntry = null;
        ResetZoom();
        UpdateUI();
        Toast("Kuva poistettu");
    }

    private void Panic()
    {
        StopInterval();
        _buffer.Clear();
        _displayedEntry = null;
        ResetZoom();
        UpdateUI();
        HideToTray();
    }

    private void SavePreset(char id)
    {
        var preset = new PresetData { X = Left, Y = Top, W = Width, H = Height };
        if (id == 'A') _settings.PresetA = preset; else _settings.PresetB = preset;
        _settings.Save();
        Toast($"Preset {id} tallennettu");
    }

    private void LoadPreset(char id)
    {
        var preset = id == 'A' ? _settings.PresetA : _settings.PresetB;
        if (preset == null) { Toast($"Preset {id} ei tallennettu"); return; }
        Left = preset.X; Top = preset.Y; Width = preset.W; Height = preset.H;
        Toast($"Preset {id} ladattu");
    }

    private void UpdateLockVisual()
    {
        RootBorder.BorderBrush = _settings.Lock
            ? new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(0xCC, 0xFF, 0x44, 0x44))
            : new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(0x44, 0xFF, 0xFF, 0xFF));
    }

    // ── Settings ──────────────────────────────────────────────────────────────

    private void OpenSettings()
    {
        var win = new SettingsWindow(_settings) { Owner = this };
        if (win.ShowDialog() == true)
        {
            bool hotkeyChanged = win.Result.GlobalHotkey != _settings.GlobalHotkey;
            _settings = win.Result;
            _settings.Save();

            if (hotkeyChanged)
            {
                var handle = new WindowInteropHelper(this).Handle;
                UnregisterHotKey(handle, HOTKEY_CAPTURE_ID);
                if (_settings.GlobalHotkey)
                    RegisterHotKey(handle, HOTKEY_CAPTURE_ID, MOD_CONTROL | MOD_SHIFT, VK_X);
            }

            ApplySettings();
            UpdateUI();
        }
    }

    // ── Export ────────────────────────────────────────────────────────────────

    private async void ExportImages()
    {
        if (_buffer.Count == 0) { Toast("Ei kuvia vietäväksi"); return; }

        var dir     = string.IsNullOrWhiteSpace(_settings.ExportDir) ? FileHelper.DefaultExportDir() : _settings.ExportDir;
        var items   = _buffer.Items.ToList();
        var format  = _settings.ExportFormat;
        var quality = _settings.Quality;

        BtnMenu.IsEnabled = false;
        Toast($"Viedään {items.Count} kuvaa...");

        try
        {
            var result = await Task.Run(() => ExportHelper.ExportImages(items, dir, format, quality));
            Toast(format == "pdf"
                ? $"PDF → {Path.GetFileName(result)}"
                : $"Viety {items.Count} kuvaa → {result}");
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Vienti epäonnistui: {ex.Message}", "ScreenBox",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally { BtnMenu.IsEnabled = true; }
    }

    private async void ExportCurrent()
    {
        var current = _buffer.Current;
        if (current == null) { Toast("Ei kuvaa vietäväksi"); return; }

        var dlg = new SaveFileDialog
        {
            Title = "Vie kuva",
            Filter = "PNG|*.png|JPEG|*.jpg|Kaikki|*.*",
            FileName = $"screenbox_{current.Timestamp:yyyyMMdd_HHmmss}"
        };
        if (dlg.ShowDialog() != true) return;

        var ext = Path.GetExtension(dlg.FileName).TrimStart('.').ToLower();
        var fmt = ext == "jpg" ? "jpeg" : (ext == "png" ? "png" : "png");

        Bitmap clone;
        try { clone = (Bitmap)current.Image.Clone(); }
        catch { Toast("Kuva ei enää saatavilla"); return; }

        try
        {
            await Task.Run(() =>
            {
                ExportHelper.SaveImage(clone, dlg.FileName, fmt, _settings.Quality);
                clone.Dispose();
            });
            Toast($"Viety → {Path.GetFileName(dlg.FileName)}");
        }
        catch (Exception ex)
        {
            clone.Dispose();
            Toast($"Vienti epäonnistui: {ex.Message}");
        }
    }

    // ── UI update ─────────────────────────────────────────────────────────────

    private void UpdateUI()
    {
        TxtCounter.Text = _buffer.Count == 0 ? "0/0" : $"{_buffer.CurrentIndex}/{_buffer.Count}";
        BtnPrev.IsEnabled = _buffer.CurrentIndex > 1;
        BtnNext.IsEnabled = _buffer.CurrentIndex < _buffer.Count;

        var current = _buffer.Current;
        if (current != null)
        {
            if (current != _displayedEntry)
            {
                CaptureImage.Source = ScreenshotHelper.ToBitmapSource(current.Image);
                _displayedEntry = current;
            }
            DropHint.Visibility = Visibility.Collapsed;
            var label = string.IsNullOrEmpty(current.Label) ? "" : $"  [{current.Label}]";
            TxtImageInfo.Text = $"{current.Image.Width} × {current.Image.Height} px  •  {current.Timestamp:HH:mm:ss}{label}";
        }
        else
        {
            CaptureImage.Source = null;
            _displayedEntry = null;
            DropHint.Visibility = Visibility.Visible;
            TxtImageInfo.Text = "";
        }
        TxtMemInfo.Text = _buffer.Count > 0 ? $"{_buffer.TotalMb:F1} MB" : "";
        AutoExportIndicator.Visibility = _settings.AutoExport ? Visibility.Visible : Visibility.Collapsed;

        UpdateThumbnailStrip();
    }

    private void UpdateThumbnailStrip()
    {
        if (!_settings.ShowThumbnailStrip) return;

        ThumbnailPanel.Children.Clear();
        int i = 0;
        foreach (var entry in _buffer.Items)
        {
            int idx = i;
            var img = new System.Windows.Controls.Image
            {
                Width  = 56,
                Height = 56,
                Stretch = System.Windows.Media.Stretch.Uniform,
                Margin = new Thickness(2),
                Cursor = Cursors.Hand,
                Source = ScreenshotHelper.ToBitmapSource(entry.Image),
                Opacity = (idx == _buffer.CurrentIndex - 1) ? 1.0 : 0.5
            };
            img.MouseLeftButtonUp += (_, _) =>
            {
                // Navigate to this index
                while (_buffer.CurrentIndex - 1 > idx) _buffer.GoPrev();
                while (_buffer.CurrentIndex - 1 < idx) _buffer.GoNext();
                ResetZoom();
                UpdateUI();
            };
            ThumbnailPanel.Children.Add(img);
            i++;
        }
    }

    private void Toast(string msg)
    {
        ToastText.Text = msg;
        ToastBorder.Visibility = Visibility.Visible;
        _toastTimer.Stop();
        _toastTimer.Start();
    }
}
