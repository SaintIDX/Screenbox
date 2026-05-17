using System.Windows;
using System.Windows.Input;

namespace ScreenBox;

public partial class RenameDialog : Window
{
    public string NewName { get; private set; } = "";

    public RenameDialog(string current)
    {
        InitializeComponent();
        TxtName.Text = current;
        Loaded += (_, _) => { TxtName.Focus(); TxtName.SelectAll(); };
    }

    private void BtnOk_Click(object sender, RoutedEventArgs e) => Confirm();
    private void BtnCancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;

    private void TxtName_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)  Confirm();
        if (e.Key == Key.Escape) DialogResult = false;
    }

    private void Confirm()
    {
        NewName = TxtName.Text.Trim();
        DialogResult = true;
    }
}
