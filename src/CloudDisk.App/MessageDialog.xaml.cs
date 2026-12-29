using System.Windows;
using System.Windows.Automation;

namespace CloudDisk.App;

public partial class MessageDialog : Window
{
    MessageDialog(string title, string text, string yes)
    {
        InitializeComponent();
        if (App.Shell is { IsVisible: true } shell) Owner = shell;
        else WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Heading.Text = title;
        Body.Text = text;
        Yes.Content = yes;
    }

    public static void Info(string title, string text)
    {
        var d = new MessageDialog(title, text, "OK");
        d.No.Visibility = Visibility.Collapsed;
        d.Yes.IsCancel = true;
        d.ShowDialog();
    }

    public static bool Confirm(string title, string text, string yes) => new MessageDialog(title, text, yes).ShowDialog() == true;

    /// <summary>Demande un nom. Null si l'utilisateur annule ou ne saisit rien.</summary>
    public static string? Prompt(string title, string text, string yes, string value = "")
    {
        var d = new MessageDialog(title, text, yes);
        d.Input.Visibility = Visibility.Visible;
        AutomationProperties.SetName(d.Input, title);
        d.Input.Text = value;
        d.Loaded += (_, _) =>
        {
            d.Input.Focus();
            var dot = value.LastIndexOf('.');
            d.Input.Select(0, dot > 0 ? dot : value.Length); // Comme l'Explorateur : sans l'extension.
        };
        return d.ShowDialog() == true && d.Input.Text.Trim() is { Length: > 0 } name ? name : null;
    }

    void OnYes(object sender, RoutedEventArgs e) => DialogResult = true;
}
