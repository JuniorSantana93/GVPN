using System.Windows;
using System.Windows.Input;

namespace GVPN;

public partial class WireSockInstallDialog : Window
{
    public WireSockInstallDialog()
    {
        InitializeComponent();
    }

    public static bool Confirm(Window owner)
    {
        var dialog = new WireSockInstallDialog { Owner = owner };
        return dialog.ShowDialog() == true;
    }

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed) DragMove();
    }

    private void Install_Click(object sender, RoutedEventArgs e) => DialogResult = true;

    private void Cancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;
}
