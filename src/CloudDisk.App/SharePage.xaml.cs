using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using CloudDisk.Core;

namespace CloudDisk.App;

public partial class SharePage : UserControl
{
    public sealed record FolderRow(string Name, string Path, bool IsShared);
    public sealed record DeviceRow(string Fingerprint, string Name, string State, bool IsConnected);

    readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    List<DeviceRow> _devices = [];

    public SharePage()
    {
        InitializeComponent();
        _timer.Tick += (_, _) => { RefreshState(); if (DateTime.Now.Second % 3 == 0) RefreshNetwork(); };
        Loaded += (_, _) => { App.Host.Changed += OnHostChanged; _timer.Start(); RefreshState(); RefreshNetwork(); RefreshFolders(); };
        Unloaded += (_, _) => { App.Host.Changed -= OnHostChanged; _timer.Stop(); };
    }

    void OnHostChanged() => Dispatcher.BeginInvoke(RefreshState);

    void RefreshState()
    {
        static Visibility Show(bool yes) => yes ? Visibility.Visible : Visibility.Collapsed;
        var running = App.Host.IsRunning;
        var code = App.Host.Code;
        Stopped.Visibility = Show(!running);
        Running.Visibility = Show(running);
        WithCode.Visibility = Show(code is not null);
        WithoutCode.Visibility = Show(code is null);
        if (code is { } c)
        {
            if (Code.Text != c.Text) Code.Text = c.Text;
            Expires.Text = $"Valable encore {Texts.Duration((c.Expires - DateTime.UtcNow).TotalSeconds)}, pour une seule personne.";
        }
        if (running)
        {
            var port = App.Host.Port == HostService.PreferredPort ? "" : ":" + App.Host.Port;
            Address.Text = "Adresse de cet ordinateur : " + string.Join(" ou ", Discovery.Links().Where(a => a.HasGateway || a.Address.ToString().StartsWith("169.254.")).Select(a => a.Address + port).DefaultIfEmpty("aucun réseau"));
        }

        var sessions = App.Host.Sessions.ToLookup(s => s.Fingerprint);
        var devices = App.Config.Read(d => d.Devices.Select(x => new DeviceRow(x.Fingerprint, x.Name, Describe(x, sessions[x.Fingerprint].FirstOrDefault()), sessions.Contains(x.Fingerprint))).ToList());
        // Ne reconstruire la liste que si elle change, pour ne pas perdre le focus du clavier.
        if (!devices.SequenceEqual(_devices)) Devices.ItemsSource = _devices = devices;
        NoDevice.Visibility = Show(devices.Count == 0);
    }

    /// <summary>Hors du fil d'affichage : Windows peut mettre du temps à répondre.</summary>
    async void RefreshNetwork()
    {
        var network = await Task.Run(PublicNetwork.Find);
        PublicPanel.Visibility = network is null ? Visibility.Collapsed : Visibility.Visible;
        var warning = $"Windows considère « {network} » comme un réseau public. Si vous êtes chez vous, ouvrez le réglage, cliquez sur « Propriétés », puis choisissez « Privé ». Ne le faites pas sur le Wi-Fi d'un lieu public.";
        if (PublicText.Text != warning) PublicText.Text = warning;
    }

    static string Describe(Device device, Session? session)
    {
        if (session is null)
            return device.AuthorizedUntil > DateTime.UtcNow ? $"Non connecté · autorisé jusqu'au {device.AuthorizedUntil.ToLocalTime():d MMMM yyyy}" : "Autorisation expirée";
        var text = $"Connecté depuis {session.ConnectedAt:HH:mm} · {Texts.Size(session.BytesSent)} envoyés";
        return DateTime.Now - session.LastRead.At < TimeSpan.FromSeconds(2) ? $"{text} · envoi de « {session.LastRead.File} »" : text;
    }

    void RefreshFolders()
    {
        var shares = App.Config.Read(d => d.Shares.ToList());
        bool Same(string a, string b) => a.Equals(b, StringComparison.OrdinalIgnoreCase);
        var standard = WindowsFolders.Detect().Select(f => new FolderRow(f.Name, f.Path, shares.Any(s => Same(s.Path, f.Path)))).ToList();
        var others = shares.Where(s => !standard.Any(f => Same(f.Path, s.Path))).Select(s => new FolderRow(s.Name, s.Path, true));
        Folders.ItemsSource = standard.Concat(others).ToList();
    }

    void OnStart(object sender, RoutedEventArgs e)
    {
        if (App.Config.Read(d => d.Shares.Count) == 0)
            MessageDialog.Info("Aucun dossier à partager", "Cochez d'abord au moins un dossier dans la liste « Dossiers partagés ».");
        else App.StartSharing();
    }

    void OnNetworkSettings(object sender, RoutedEventArgs e) => Process.Start(new ProcessStartInfo("ms-settings:network-status") { UseShellExecute = true });
    void OnStop(object sender, RoutedEventArgs e) => App.Host.Stop();
    void OnNewCode(object sender, RoutedEventArgs e) => App.Host.NewCode();
    void OnRevokeCode(object sender, RoutedEventArgs e) => App.Host.RevokeCode();

    void OnCopy(object sender, RoutedEventArgs e)
    {
        try { Clipboard.SetText(Code.Text); }
        catch (COMException) { MessageDialog.Info("La copie n'a pas fonctionné", "Un autre logiciel utilise le presse-papiers. Réessayez dans un instant."); }
    }

    void OnToggleFolder(object sender, RoutedEventArgs e)
    {
        var row = (FolderRow)((CheckBox)sender).DataContext;
        if (row.IsShared) App.Config.Update(d => d.Shares.RemoveAll(s => s.Path.Equals(row.Path, StringComparison.OrdinalIgnoreCase)));
        else AddShare(row.Name, row.Path);
        RefreshFolders();
    }

    void OnAddFolder(object sender, RoutedEventArgs e)
    {
        var picker = new Microsoft.Win32.OpenFolderDialog { Title = "Choisir un dossier à partager" };
        if (picker.ShowDialog() != true) return;
        var name = Path.GetFileName(picker.FolderName.TrimEnd('\\'));
        AddShare(name.Length > 0 ? name : "Disque " + picker.FolderName[..1], picker.FolderName);
        RefreshFolders();
    }

    static void AddShare(string name, string path)
    {
        if (WindowsFolders.WhyNotShareable(path) is { } reason)
        {
            MessageDialog.Info("Ce dossier ne peut pas être partagé", reason);
            return;
        }
        App.Config.Update(d =>
        {
            if (d.Shares.Any(s => s.Path.Equals(path, StringComparison.OrdinalIgnoreCase))) return;
            var unique = name;
            for (var n = 2; d.Shares.Any(s => s.Name.Equals(unique, StringComparison.OrdinalIgnoreCase)); n++) unique = $"{name} ({n})";
            d.Shares.Add(new Share(Guid.NewGuid().ToString("N"), unique, path));
        });
    }

    static DeviceRow RowOf(object sender) => (DeviceRow)((Button)sender).DataContext;

    void OnRights(object sender, RoutedEventArgs e)
    {
        var row = RowOf(sender);
        var rights = App.Config.Read(d => d.Devices.Find(x => x.Fingerprint == row.Fingerprint)?.Rights.ToDictionary());
        if (rights is null) return;
        var dialog = new RightsDialog(row.Name, rights, isRequest: false) { Owner = App.Shell };
        if (dialog.ShowDialog() == true)
            App.Config.Update(d => { if (d.Devices.Find(x => x.Fingerprint == row.Fingerprint) is { } device) device.Rights = dialog.Result; });
    }

    void OnDisconnect(object sender, RoutedEventArgs e)
    {
        foreach (var s in App.Host.Sessions.Where(s => s.Fingerprint == RowOf(sender).Fingerprint)) s.Close();
    }

    void OnRevoke(object sender, RoutedEventArgs e)
    {
        var row = RowOf(sender);
        if (MessageDialog.Confirm($"Retirer l'accès de « {row.Name} » ?", "Cet appareil sera déconnecté. Il lui faudra un nouveau code pour revenir.", "Retirer l'accès"))
            App.Host.Revoke(row.Fingerprint);
    }
}
