using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using ScreenBox.Helpers;
using ScreenBox.Models;

namespace ScreenBox;

public partial class SettingsWindow : Window
{
    public Settings Result { get; private set; }
    private readonly Settings _original;

    public SettingsWindow(Settings current)
    {
        InitializeComponent();
        _original = current;
        Result = current;
        LoadValues(current);
    }

    private void LoadValues(Settings s)
    {
        TxtMaxImages.Text = s.MaxImages.ToString();
        TxtMaxMb.Text     = s.MaxMb.ToString();
        SelectComboByTag(CmbBufferFull, s.BufferFull);
        TxtIntervalSecs.Text = s.IntervalSecs.ToString();
        TxtAutoClear.Text    = s.AutoClearMinutes.ToString();
        SelectComboByTag(CmbIntervalFull, s.IntervalFull);
        TxtExportDir.Text = s.ExportDir;
        SelectComboByTag(CmbFormat, s.ExportFormat);
        TxtQuality.Text       = s.Quality.ToString();
        ChkTimestamp.IsChecked = s.TimestampOverlay;
        ChkNoHistory.IsChecked = s.NoHistory;
        ChkUseWgc.IsChecked    = s.UseWgcCapture;

        // UX toggles
        ChkClipboardImport.IsChecked    = s.ClipboardImport;
        ChkAllowImageNaming.IsChecked   = s.AllowImageNaming;
        ChkShowThumbnailStrip.IsChecked = s.ShowThumbnailStrip;

        // v1 fields
        ChkAutoExport.IsChecked      = s.AutoExport;
        TxtAutoExportDir.Text        = s.AutoExportDir;
        ChkStartWithWindows.IsChecked = StartupHelper.IsEnabled();
        ChkGlobalHotkey.IsChecked    = s.GlobalHotkey;
    }

    private static void SelectComboByTag(ComboBox cmb, string tag)
    {
        foreach (ComboBoxItem item in cmb.Items)
            if (item.Tag?.ToString() == tag) { cmb.SelectedItem = item; return; }
        if (cmb.Items.Count > 0) cmb.SelectedIndex = 0;
    }

    private static string GetComboTag(ComboBox cmb, string fallback)
    {
        if (cmb.SelectedItem is ComboBoxItem item && item.Tag is string tag) return tag;
        return fallback;
    }

    private void BtnBrowse_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "Valitse vientikansio" };
        if (dlg.ShowDialog() == true) TxtExportDir.Text = dlg.FolderName;
    }

    private void BtnBrowseAutoExport_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "Valitse auto-export kansio" };
        if (dlg.ShowDialog() == true) TxtAutoExportDir.Text = dlg.FolderName;
    }

    private void BtnSave_Click(object sender, RoutedEventArgs e)
    {
        var warnings = new List<string>();

        if (!int.TryParse(TxtMaxImages.Text, out int maxImg) || maxImg < 1)
            { maxImg = 100; warnings.Add($"Max kuvat: '{TxtMaxImages.Text}' → 100"); TxtMaxImages.Text = "100"; }
        if (!int.TryParse(TxtMaxMb.Text, out int maxMb) || maxMb < 1)
            { maxMb = 50; warnings.Add($"Max MB: '{TxtMaxMb.Text}' → 50"); TxtMaxMb.Text = "50"; }
        if (!int.TryParse(TxtIntervalSecs.Text, out int interval) || interval < 1)
            { interval = 5; warnings.Add($"Väli: '{TxtIntervalSecs.Text}' → 5"); TxtIntervalSecs.Text = "5"; }
        if (!int.TryParse(TxtAutoClear.Text, out int autoClear) || autoClear < 0)
            { autoClear = 0; warnings.Add($"Auto clear: '{TxtAutoClear.Text}' → 0"); TxtAutoClear.Text = "0"; }
        if (!int.TryParse(TxtQuality.Text, out int quality) || quality < 1 || quality > 100)
            { quality = 85; warnings.Add($"Laatu: '{TxtQuality.Text}' → 85"); TxtQuality.Text = "85"; }

        if (warnings.Count > 0)
        {
            MessageBox.Show("Korjattu automaattisesti:\n\n" + string.Join("\n", warnings),
                "Asetukset", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        // Apply startup setting immediately
        StartupHelper.Set(ChkStartWithWindows.IsChecked == true);

        Result = new Settings
        {
            MaxImages        = maxImg,
            MaxMb            = maxMb,
            BufferFull       = GetComboTag(CmbBufferFull, "warn"),
            IntervalSecs     = interval,
            AutoClearMinutes = autoClear,
            IntervalFull     = GetComboTag(CmbIntervalFull, "stop"),
            ExportDir        = TxtExportDir.Text.Trim(),
            ExportFormat     = GetComboTag(CmbFormat, "png"),
            Quality          = quality,
            TimestampOverlay = ChkTimestamp.IsChecked == true,
            NoHistory        = ChkNoHistory.IsChecked == true,
            UseWgcCapture    = ChkUseWgc.IsChecked == true,
            // UX toggles
            ClipboardImport    = ChkClipboardImport.IsChecked == true,
            AllowImageNaming   = ChkAllowImageNaming.IsChecked == true,
            ShowThumbnailStrip = ChkShowThumbnailStrip.IsChecked == true,
            // v1 fields
            AutoExport       = ChkAutoExport.IsChecked == true,
            AutoExportDir    = TxtAutoExportDir.Text.Trim(),
            GlobalHotkey     = ChkGlobalHotkey.IsChecked == true,
            StartWithWindows = ChkStartWithWindows.IsChecked == true,
            // Preserve window/runtime fields
            Version  = _original.Version,
            WindowX  = _original.WindowX,
            WindowY  = _original.WindowY,
            WindowW  = _original.WindowW,
            WindowH  = _original.WindowH,
            Lock     = _original.Lock,
            AutoSnap = _original.AutoSnap,
            PresetA  = _original.PresetA,
            PresetB  = _original.PresetB,
        };
        DialogResult = true;
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;
}
