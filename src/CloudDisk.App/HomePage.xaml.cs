using System.Windows;
using System.Windows.Controls;

namespace CloudDisk.App;

public partial class HomePage : UserControl
{
    public HomePage() => InitializeComponent();
    void OnShare(object sender, RoutedEventArgs e) => App.Shell!.Go(new SharePage());
    void OnAccess(object sender, RoutedEventArgs e) => App.Shell!.GoAccess();
}
