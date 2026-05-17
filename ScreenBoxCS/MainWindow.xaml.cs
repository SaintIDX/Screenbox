using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media.Animation;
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

    private readonly DispatcherTimer _intervalTimer = new();
    private readonly DispatcherTimer _autoSnapTimer = new();
    private readonly DispatcherTimer _autoClearTimer = new();
    private readonly DispatcherTimer _toastTimer = new();

    private WinForms.NotifyIcon? _trayIcon;
    private bool _isHiddenToTray;
    private CaptureEntry? _displayedEntry;

    // WM_NCHITTEST / WM_GETMINMAXINFO constants
    private const int WM_NCHITTEST = 0x0084;
    private const int WM_GETMINMAXINFO = 0x0024;
    private const int HTCLIENT = 1, HTCAPTION = 2;
    private const int HTLEFT = 10, HTRIGHT = 11, HTTOP = 12;
    private const int HTTOPLEFT = 13, HTTOPRIGHT = 14;
    private const int HTBOTTOM = 15, HTBOTTOMLEFT = 16, HTBOTTOMRIGHT = 17;

    [StructLayout(LayoutKind.Sequential)]
    private struct MINMAXINFO
    {
        public PTMM ptReserved, ptMaxSize, ptMaxPosition, ptMinTrackSize, ptMaxTrackSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PTMM { public int X, Y; }

    public MainWindow()
    {
        InitializeComponent();
        ApplySettings();
        SetupTray();
        SetupTimers();

        Left = _settings.WindowX;
        Top = _settings.WindowY;
        Width = _settings.WindowW;
        Height = _settings.WindowH;

        Loaded += (_, _) => UpdateLockVisual();
    }

    // ── Window chrome ────────────────────────────────────────────────────────

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var source = HwndSource.FromHwnd(new WindowInteropHelper(this).Handle);
        source?.AddHook(WndProc);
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

        if (msg == WM_NCHITTEST && !_settings.Lock)
        {
            int raw = lParam.ToInt32();
            int sx = (short)(raw & 0xFFFF);
            int sy = (short)((raw >> 16) & 0xFFFF);
            var client = PointFromScreen(new System.Windows.Point(sx, sy));
            double edge = 8, w = ActualWidth, h = ActualHeight;

            bool left = client.X < edge, right = client.X > w - edge;
            bool top = client.Y < edge, bottom = client.Y > h - edge;

            if (top && left) { handled = true; return (IntPtr)HTTOPLEFT; }
            if (top && right) { handled = true; return (IntPtr)HTTOPRIGHT; }
            if (bottom && left) { handled = true; return (IntPtr)HTBOTTOMLEFT; }
            if (bottom && right) { handled = true; return (IntPtr)HTBOTTOMRIGHT; }
            if (left) { handled = true; return (IntPtr)HTLEFT; }
            if (right) { handled = true; return (IntPtr)HTRIGHT; }
            if (top) { handled = true; return (IntPtr)HTTOP; }
            if (bottom) { handled = true; return (IntPtr)HTBOTTOM; }
        }
        return IntPtr.Zero;
    }

    private void Grip_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed && !_settings.Lock)
            DragMove();
    }

    protected override void OnLocationChanged(EventArgs e)
    {
        base.OnLocationChanged(e);
        _settings.WindowX = Left;
        _settings.WindowY = Top;
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo info)
    {
        base.OnRenderSizeChanged(info);
        _settings.WindowW = ActualWidth;
        _settings.WindowH = ActualHeight;
    }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        e.Cancel = true;
        HideToTray();
    }

    protected override void OnClosed(EventArgs e)
    {
        _settings.Save();
        _trayIcon?.Dispose();
        _buffer.Clear();
        base.OnClosed(e);
    }

    // ── Tray ─────────────────────────────────────────────────────────────────

    private void SetupTray()
    {
        _trayIcon = new WinForms.NotifyIcon
        {
            Text = "ScreenBox",
            Visible = true
        };

        // Try to load icon from assets folder
        var iconPath = Path.Combine(AppContext.BaseDirectory, "assets", "screenbox.ico");
        if (File.Exists(iconPath))
            _trayIcon.Icon = new System.Drawing.Icon(iconPath);
        else
            _trayIcon.Icon = WinForms.SystemIcons.Application;

        var menu = new WinForms.ContextMenuStrip();
        menu.Items.Add("Näytä", null, (_, _) => ShowFromTray());
        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add("Sulje", null, (_, _) => { _trayIcon.Visible = false; Application.Current.Shutdown(); });
        _trayIcon.ContextMenuStrip = menu;
        _trayIcon.DoubleClick += (_, _) => ShowFromTray();
    }

    private void HideToTray()
    {
        _isHiddenToTray = true;
        Hide();
        _settings.Save();
    }

    private void ShowFromTray()
    {
        Dispatcher.Invoke(() =>
        {
            Show();
            WindowState = WindowState.Normal;
            Activate();
            _isHiddenToTray = false;
        });
    }

    // ── Timers ────────────────────────────────────────────────────────────────

    private void SetupTimers()
    {
        _intervalTimer.Tick += (_, _) => IntervalTick();

        _autoSnapTimer.Interval = TimeSpan.FromMilliseconds(40);
        _autoSnapTimer.Tick += (_, _) => AutoSnapTick();

        _toastTimer.Interval = TimeSpan.FromSeconds(3);
        _toastTimer.Tick += (_, _) => { ToastBorder.Visibility = Visibility.Collapsed; _toastTimer.Stop(); };

        _autoClearTimer.Tick += (_, _) => { _buffer.Clear(); UpdateUI(); };
    }

    private void ApplySettings()
    {
        if (_settings.AutoSnap) _autoSnapTimer.Start();
        else _autoSnapTimer.Stop();

        _autoClearTimer.Stop();
        if (_settings.AutoClearMinutes > 0)
        {
            _autoClearTimer.Interval = TimeSpan.FromMinutes(_settings.AutoClearMinutes);
            _autoClearTimer.Start();
        }

        // Restart interval with new timing if it was already running
        if (_intervalTimer.IsEnabled)
        {
            _intervalTimer.Stop();
            _intervalTimer.Interval = TimeSpan.FromSeconds(Math.Max(1, _settings.IntervalSecs));
            _intervalTimer.Start();
        }
    }

    // ── Capture ───────────────────────────────────────────────────────────────

    private (double sx, double sy) GetDpiScale()
    {
        var src = PresentationSource.FromVisual(this);
        if (src == null) return (1, 1);
        return (src.CompositionTarget.TransformToDevice.M11,
                src.CompositionTarget.TransformToDevice.M22);
    }

    private void BtnCapture_Click(object sender, RoutedEventArgs e) => Capture();

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        switch (e.Key)
        {
            case Key.C when Keyboard.Modifiers == ModifierKeys.None: Capture(); break;
            case Key.Delete when Keyboard.Modifiers == ModifierKeys.None: DeleteCurrent(); break;
            case Key.Left when Keyboard.Modifiers == ModifierKeys.None: _buffer.GoPrev(); UpdateUI(); break;
            case Key.Right when Keyboard.Modifiers == ModifierKeys.None: _buffer.GoNext(); UpdateUI(); break;
            case Key.Escape: HideToTray(); break;
        }
    }

    private void Capture()
    {
        if (_capturing) return;

        bool full = _buffer.Count >= _settings.MaxImages ||
                    _buffer.TotalMb >= _settings.MaxMb;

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
                    var result = MessageBox.Show(
                        $"Puskuri täynnä ({_buffer.Count} kuvaa, {_buffer.TotalMb:F1} MB).\nPoista vanhin?",
                        "ScreenBox", MessageBoxButton.YesNo, MessageBoxImage.Question);
                    if (result != MessageBoxResult.Yes) return;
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

            bmp = ScreenshotHelper.CaptureScreen(x, y, w, h);

            if (_settings.TimestampOverlay)
            {
                var stamped = ScreenshotHelper.ApplyTimestamp(bmp);
                bmp.Dispose();
                bmp = stamped;
            }

            _buffer.Add(new CaptureEntry(bmp, DateTime.Now));
            bmp = null;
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

        bool full = _buffer.Count >= _settings.MaxImages ||
                    _buffer.TotalMb >= _settings.MaxMb;
        if (full)
        {
            if (_settings.IntervalFull == "stop")
            {
                StopInterval();
                Toast("⏹ Autokaappaus päättyi — puskuri täynnä");
                return;
            }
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

            bmp = ScreenshotHelper.CaptureScreen(x, y, w, h);

            if (_settings.TimestampOverlay)
            {
                var stamped = ScreenshotHelper.ApplyTimestamp(bmp);
                bmp.Dispose();
                bmp = stamped;
            }

            _buffer.Add(new CaptureEntry(bmp, DateTime.Now));
            bmp = null;
        }
        catch (Exception ex)
        {
            bmp?.Dispose();
            Toast($"Kaappaus epäonnistui: {ex.Message}");
        }
        finally
        {
            Show();
            _capturing = false;
            UpdateUI();
        }
    }

    // ── AutoSnap ──────────────────────────────────────────────────────────────

    private void AutoSnapTick()
    {
        if (_settings.Lock) return;
        var wb = AutoSnapHelper.GetWindowUnderCursor();
        if (wb == null) return;

        // Get DPI scale so we can mix physical pixels (cursor, GetWindowRect) with WPF logical units
        var source = PresentationSource.FromVisual(this);
        if (source == null) return;
        double sx = source.CompositionTarget.TransformToDevice.M11;
        double sy = source.CompositionTarget.TransformToDevice.M22;

        // Cursor is in physical pixels; convert our window bounds to physical for comparison
        var cursor = WinForms.Cursor.Position;
        double physLeft = Left * sx, physTop = Top * sy;
        double physW = ActualWidth * sx, physH = ActualHeight * sy;
        if (cursor.X >= physLeft && cursor.X <= physLeft + physW &&
            cursor.Y >= physTop && cursor.Y <= physTop + physH)
            return;

        // wb is in physical pixels; convert to WPF logical units
        Left = wb.X / sx;
        Top = wb.Y / sy;
        Width = wb.W / sx;
        Height = wb.H / sy;
    }

    // ── Import / Drop ─────────────────────────────────────────────────────────

    private void BtnImport_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Multiselect = true,
            Filter = "Kuvat|*.png;*.jpg;*.jpeg;*.bmp;*.webp|Kaikki|*.*"
        };
        if (dlg.ShowDialog() == true)
            LoadPaths(dlg.FileNames);
    }

    private void CaptureArea_DragEnter(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            e.Effects = DragDropEffects.Copy;
            DropOverlay.Visibility = Visibility.Visible;
        }
        else e.Effects = DragDropEffects.None;
    }

    private void CaptureArea_DragLeave(object sender, DragEventArgs e)
        => DropOverlay.Visibility = Visibility.Collapsed;

    private void CaptureArea_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop)
            ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void CaptureArea_Drop(object sender, DragEventArgs e)
    {
        DropOverlay.Visibility = Visibility.Collapsed;
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        var files = (string[])e.Data.GetData(DataFormats.FileDrop);
        LoadPaths(files);
    }

    private void LoadPaths(string[] paths)
    {
        int loaded = 0, skipped = 0;
        foreach (var path in paths)
        {
            if (!FileHelper.IsAllowedImageFile(path)) { skipped++; continue; }
            if (_buffer.Count >= _settings.MaxImages || _buffer.TotalMb >= _settings.MaxMb) break;

            try
            {
                var bmp = new Bitmap(path);
                _buffer.Add(new CaptureEntry(bmp, File.GetCreationTime(path)));
                loaded++;
            }
            catch { skipped++; }
        }
        UpdateUI();
        var msg = $"Tuotu {loaded} kuvaa";
        if (skipped > 0) msg += $" ({skipped} ohitettu)";
        Toast(msg);
    }

    // ── Navigation ────────────────────────────────────────────────────────────

    private void BtnPrev_Click(object sender, RoutedEventArgs e) { _buffer.GoPrev(); UpdateUI(); }
    private void BtnNext_Click(object sender, RoutedEventArgs e) { _buffer.GoNext(); UpdateUI(); }

    // ── Menu ──────────────────────────────────────────────────────────────────

    private void BtnMenu_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { IsOpen = false };

        menu.Items.Add(MakeMenuItem("Preset A tallenna", () => SavePreset('A')));
        menu.Items.Add(MakeMenuItem("Preset A lataa", () => LoadPreset('A')));
        menu.Items.Add(MakeMenuItem("Preset B tallenna", () => SavePreset('B')));
        menu.Items.Add(MakeMenuItem("Preset B lataa", () => LoadPreset('B')));
        menu.Items.Add(new Separator());
        menu.Items.Add(MakeMenuItem(_settings.Lock ? "🔒 Lukitus: päällä" : "🔓 Lukitus: pois", ToggleLock));
        menu.Items.Add(MakeMenuItem("Palauta oletuskoko", ResetSize));
        menu.Items.Add(MakeMenuItem(_settings.AutoSnap ? "AutoSnap: päällä" : "AutoSnap: pois", ToggleAutoSnap));
        menu.Items.Add(new Separator());
        menu.Items.Add(MakeMenuItem("Asetukset...", OpenSettings));
        menu.Items.Add(new Separator());
        menu.Items.Add(MakeMenuItem("Vie kuvat...", ExportImages));
        menu.Items.Add(MakeMenuItem("Poista nykyinen  [Del]", DeleteCurrent));
        menu.Items.Add(MakeMenuItem("Tyhjennä puskuri", ClearBuffer));
        menu.Items.Add(new Separator());
        menu.Items.Add(MakeMenuItem(
            _intervalTimer.IsEnabled ? "⏹ Pysäytä autokaappaus" : "▶ Käynnistä autokaappaus",
            ToggleInterval));
        menu.Items.Add(new Separator());
        menu.Items.Add(MakeMenuItem("Panic — tyhjennä ja piilota", Panic));
        menu.Items.Add(MakeMenuItem("Piilota  [Esc]", HideToTray));
        menu.Items.Add(MakeMenuItem("Sulje", () => { if (_trayIcon != null) _trayIcon.Visible = false; Application.Current.Shutdown(); }));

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

    private void ToggleLock()
    {
        _settings.Lock = !_settings.Lock;
        UpdateLockVisual();
        Toast(_settings.Lock ? "Ikkuna lukittu" : "Ikkuna vapautettu");
    }

    private void UpdateLockVisual()
    {
        RootBorder.BorderBrush = _settings.Lock
            ? new System.Windows.Media.SolidColorBrush(
                System.Windows.Media.Color.FromArgb(0xCC, 0xFF, 0x44, 0x44))
            : new System.Windows.Media.SolidColorBrush(
                System.Windows.Media.Color.FromArgb(0x44, 0xFF, 0xFF, 0xFF));
    }

    private void ResetSize() { Width = 420; Height = 340; }

    private void ToggleAutoSnap()
    {
        _settings.AutoSnap = !_settings.AutoSnap;
        ApplySettings();
        Toast(_settings.AutoSnap ? "AutoSnap päällä" : "AutoSnap pois");
    }

    private void ToggleInterval()
    {
        if (_intervalTimer.IsEnabled) StopInterval();
        else StartInterval();
    }

    private void ClearBuffer() { _buffer.Clear(); UpdateUI(); Toast("Puskuri tyhjennetty"); }

    private void DeleteCurrent()
    {
        int idx = _buffer.CurrentIndex - 1;
        if (idx < 0) return;
        _buffer.Remove(idx);
        _displayedEntry = null;
        UpdateUI();
        Toast("Kuva poistettu");
    }

    private void Panic()
    {
        StopInterval();
        _buffer.Clear();
        _displayedEntry = null;
        UpdateUI();
        HideToTray();
    }

    private void SavePreset(char id)
    {
        var preset = new PresetData { X = Left, Y = Top, W = Width, H = Height };
        if (id == 'A') _settings.PresetA = preset;
        else _settings.PresetB = preset;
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

    // ── Settings window ───────────────────────────────────────────────────────

    private void OpenSettings()
    {
        var win = new SettingsWindow(_settings) { Owner = this };
        if (win.ShowDialog() == true)
        {
            _settings = win.Result;
            _settings.Save();
            ApplySettings();
            UpdateUI();
        }
    }

    // ── Export ────────────────────────────────────────────────────────────────

    private void ExportImages()
    {
        if (_buffer.Count == 0) { Toast("Ei kuvia vietäväksi"); return; }

        var dir = string.IsNullOrWhiteSpace(_settings.ExportDir)
            ? FileHelper.DefaultExportDir()
            : _settings.ExportDir;

        try
        {
            var result = ExportHelper.ExportImages(_buffer.Items, dir, _settings.ExportFormat, _settings.Quality);
            Toast(_settings.ExportFormat == "pdf"
                ? $"PDF → {Path.GetFileName(result)}"
                : $"Viety {_buffer.Count} kuvaa → {result}");
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Vienti epäonnistui: {ex.Message}", "ScreenBox",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    // ── UI update ─────────────────────────────────────────────────────────────

    private void UpdateUI()
    {
        TxtCounter.Text = _buffer.Count == 0
            ? "0/0"
            : $"{_buffer.CurrentIndex}/{_buffer.Count}";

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
        }
        else
        {
            CaptureImage.Source = null;
            _displayedEntry = null;
            DropHint.Visibility = Visibility.Visible;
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
