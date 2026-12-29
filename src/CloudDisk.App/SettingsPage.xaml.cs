using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using CloudDisk.Core;
using CloudDisk.Drive;

namespace CloudDisk.App;

/// <summary>Chaque réglage est enregistré dès qu'il change.</summary>
public partial class SettingsPage : UserControl
{
    public SettingsPage()
    {
        InitializeComponent();
        App.Config.Read(d =>
        {
            PcName.Text = d.DeviceName;
            Theme.SelectedValue = d.Theme;
            CodeMinutes.SelectedValue = d.CodeMinutes.ToString();
            Keep.IsChecked = d.KeepSharingWhenClosed;
            DriveEnabled.IsChecked = d.DriveEnabled;
            AutoUpdate.IsChecked = d.AutoUpdate;
            UpdateState.Text = $"Version installée : {Updates.Current.ToString(3)}";
            UpdateOptions.Visibility = Updates.IsAvailable ? Visibility.Visible : Visibility.Collapsed;
            Programs.IsChecked = d.DriveAllowsPrograms;
            DriveLetter.ItemsSource = Enumerable.Range('D', 'Z' - 'D' + 1).Reverse().Select(c => (char)c + ":").ToList();
            DriveLetter.SelectedItem = d.DriveLetter + ":";
            return true;
        });
        if (RemoteDrive.IsAvailable) return;
        DriveMissing.Visibility = Visibility.Visible;
        DriveEnabled.IsEnabled = Programs.IsEnabled = DriveLetter.IsEnabled = false;
    }

    void OnDriveChanged(object sender, RoutedEventArgs e) => UpdateDrive(d => d.DriveEnabled = DriveEnabled.IsChecked == true);

    static void UpdateDrive(Action<ConfigData> change)
    {
        App.Config.Update(change);
        App.Shell!.ApplyDriveSettings();
    }

    void OnAutoUpdateChanged(object sender, RoutedEventArgs e) => App.Config.Update(d => d.AutoUpdate = AutoUpdate.IsChecked == true);

    async void OnCheckNow(object sender, RoutedEventArgs e)
    {
        CheckNow.IsEnabled = false;
        UpdateState.Text = "Recherche…";
        try { UpdateState.Text = await App.Shell!.CheckUpdateAsync() ? "Une nouvelle version est disponible." : $"Vous avez la dernière version ({Updates.Current.ToString(3)})."; }
        catch (CloudDiskException error) { UpdateState.Text = Texts.Error(error); }
        finally { CheckNow.IsEnabled = true; }
    }

    void OnProgramsChanged(object sender, RoutedEventArgs e)
    {
        if (Programs.IsChecked == true && !MessageDialog.Confirm("Autoriser les programmes ?",
            "Un programme lancé depuis ce lecteur agit sur votre ordinateur, et Windows ne vous avertira pas qu'il vient d'un autre PC. N'autorisez que si vous faites confiance aux ordinateurs auxquels vous vous connectez.", "Autoriser"))
            Programs.IsChecked = false;
        UpdateDrive(d => d.DriveAllowsPrograms = Programs.IsChecked == true);
    }

    void OnLetterChanged(object sender, SelectionChangedEventArgs e)
    {
        if (IsLoaded && DriveLetter.SelectedItem is string letter) UpdateDrive(d => d.DriveLetter = letter[0]);
    }

    void OnLink(object sender, System.Windows.Navigation.RequestNavigateEventArgs e) =>
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true });

    void OnNameKey(object sender, KeyEventArgs e) { if (e.Key == Key.Enter) OnNameChanged(sender, e); }

    void OnNameChanged(object sender, RoutedEventArgs e)
    {
        if (PcName.Text.Trim().Length == 0) PcName.Text = Environment.MachineName;
        PcName.Text = Wire.CleanName(PcName.Text);
        App.Config.Update(d => d.DeviceName = PcName.Text);
        App.Shell!.RefreshState();
    }

    void OnThemeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || Theme.SelectedValue is not string theme) return;
        App.Config.Update(d => d.Theme = theme);
        Application.Current.ThemeMode = new ThemeMode(theme);
    }

    void OnMinutesChanged(object sender, SelectionChangedEventArgs e)
    {
        if (IsLoaded && CodeMinutes.SelectedValue is string minutes) App.Config.Update(d => d.CodeMinutes = int.Parse(minutes));
    }

    void OnKeepChanged(object sender, RoutedEventArgs e) => App.Config.Update(d => d.KeepSharingWhenClosed = Keep.IsChecked == true);
}
