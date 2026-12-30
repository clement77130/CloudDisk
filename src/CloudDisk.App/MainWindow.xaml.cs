using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using CloudDisk.Core;
using Forms = System.Windows.Forms;

namespace CloudDisk.App;

public partial class MainWindow : Window
{
    readonly Forms.NotifyIcon _tray;
    readonly Forms.ToolStripMenuItem _trayState = new() { Enabled = false }, _trayToggle = new();
    /// <summary>Connexion ouverte vers un autre PC. Elle survit au changement de page.</summary>
    ExplorerPage? _explorer;
    bool _quitting, _toldAboutTray, _updating;
    readonly System.Windows.Threading.DispatcherTimer _updateTimer = new() { Interval = TimeSpan.FromDays(1) };
    Release? _update;

    public MainWindow()
    {
        InitializeComponent();
        TransferList.ItemsSource = App.Transfers.Items;
        App.Transfers.Items.CollectionChanged += (_, _) =>
            TransfersPanel.Visibility = App.Transfers.Items.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Ouvrir CloudDisk", null, (_, _) => Reveal());
        menu.Items.Add(_trayState);
        menu.Items.Add(_trayToggle);
        menu.Items.Add("Voir les connexions", null, (_, _) => { Reveal(); Go(new SharePage()); });
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("Quitter", null, (_, _) => Quit());
        _trayToggle.Click += (_, _) => { if (App.Host.IsRunning) App.Host.Stop(); else App.StartSharing(); };
        _tray = new Forms.NotifyIcon { Icon = System.Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath!), ContextMenuStrip = menu, Visible = true };
        _tray.MouseClick += (_, e) => { if (e.Button == Forms.MouseButtons.Left) Reveal(); };

        App.Host.Changed += () => Dispatcher.BeginInvoke(RefreshState);
        App.Host.Notice += text => Dispatcher.BeginInvoke(() => Notify(text));
        RefreshState();
        GoHome();
        if (Updates.IsAvailable)
        {
            _updateTimer.Tick += async (_, _) => await AutoCheckUpdateAsync();
            _updateTimer.Start();
            _ = AutoCheckUpdateAsync();
        }
    }

    async Task AutoCheckUpdateAsync()
    {
        if (!App.Config.Read(d => d.AutoUpdate)) return;
        try { if (await CheckUpdateAsync() && !IsVisible) Notify("Une nouvelle version de CloudDisk est disponible."); }
        catch (CloudDiskException) { /* Sans Internet, CloudDisk continue normalement. Nouvel essai demain. */ }
    }

    /// <summary>Affiche la bannière et renvoie vrai si une version plus récente existe.</summary>
    public async Task<bool> CheckUpdateAsync()
    {
        if (_updating) return true;
        _update = await Updates.CheckAsync();
        if (_update is null) return false;
        UpdateText.Text = $"CloudDisk {_update.Version} est disponible.";
        UpdatePanel.Visibility = Visibility.Visible;
        return true;
    }

    void OnUpdateLater(object sender, RoutedEventArgs e) => UpdatePanel.Visibility = Visibility.Collapsed;

    async void OnUpdate(object sender, RoutedEventArgs e)
    {
        if (_update is null || _updating) return;
        if ((App.Host.Sessions.Count > 0 || App.Transfers.AnyActive || _explorer is { IsConnected: true })
            && !MessageDialog.Confirm("Mettre à jour maintenant ?", "CloudDisk va se fermer puis se rouvrir. Les connexions et les transferts en cours seront coupés, et le partage devra être réactivé.", "Mettre à jour")) return;
        _updating = true;
        UpdateNow.IsEnabled = UpdateLater.IsEnabled = false;
        try
        {
            await Updates.InstallAsync(_update, (done, total) => Dispatcher.BeginInvoke(() => UpdateText.Text = $"Téléchargement de la mise à jour : {100 * done / total} %"));
        }
        catch (Exception error) when (error is CloudDiskException or IOException or UnauthorizedAccessException or Win32Exception)
        {
            // Le message général parle d'un dossier à choisir, ce qui n'existe pas ici.
            UpdateText.Text = error is UnauthorizedAccessException ? "Windows bloque la mise à jour. Redémarrez l'ordinateur, puis réessayez." : Texts.Error(error);
            _updating = false;
            UpdateNow.IsEnabled = UpdateLater.IsEnabled = true;
        }
    }

    public void Go(UserControl page)
    {
        Page.Content = page;
        Back.Visibility = page is HomePage ? Visibility.Collapsed : Visibility.Visible;
    }

    public void GoHome() => Go(new HomePage());

    /// <summary>Page d'accès : l'explorateur si une connexion est ouverte, sinon la saisie du code.</summary>
    public void GoAccess() => Go(_explorer ?? (UserControl)new AccessPage());

    public void ApplyDriveSettings() => _explorer?.ApplyDriveSettings();

    public void OpenExplorer(RemotePc pc) => Go(_explorer = new ExplorerPage(pc));

    public void CloseExplorer()
    {
        _explorer = null;
        Go(new AccessPage());
    }

    public void Notify(string text) => _tray.ShowBalloonTip(5000, "CloudDisk", text, Forms.ToolTipIcon.None);

    public void RefreshState()
    {
        if (_quitting) return;
        var running = App.Host.IsRunning;
        var count = App.Host.Sessions.Count;
        StateText.Text = !running ? "Partage arrêté" : count switch { 0 => "Partage activé", 1 => "Partage activé · 1 appareil connecté", _ => $"Partage activé · {count} appareils connectés" };
        StateDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, running ? "SystemFillColorSuccessBrush" : "TextFillColorDisabledBrush");
        PcName.Text = App.Config.Read(d => d.DeviceName);
        _tray.Text = "CloudDisk · " + (running ? "partage activé" : "partage arrêté");
        _trayState.Text = StateText.Text;
        _trayToggle.Text = running ? "Arrêter le partage" : "Activer le partage";
    }

    public void Reveal()
    {
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (_quitting) return;
        e.Cancel = true;
        if ((App.Host.IsRunning || _explorer is { IsConnected: true }) && App.Config.Read(d => d.KeepSharingWhenClosed))
        {
            Hide();
            if (!_toldAboutTray) Notify("CloudDisk continue en arrière-plan. Pour le quitter, utilisez son icône près de l'horloge.");
            _toldAboutTray = true;
            return;
        }
        if (App.Host.Sessions.Count > 0 && !MessageDialog.Confirm("Arrêter le partage ?", "Un appareil est connecté à votre ordinateur. Il perdra l'accès à vos fichiers.", "Quitter")) return;
        if (App.Transfers.AnyActive && !MessageDialog.Confirm("Arrêter les transferts ?", "Des copies sont en cours. Vous pourrez les reprendre en relançant la même copie vers le même dossier.", "Quitter")) return;
        Dispatcher.BeginInvoke(Quit); // WPF interdit de fermer la fenêtre pendant OnClosing.
    }

    public void Quit()
    {
        if (_quitting) return;
        _quitting = true;
        _tray.Dispose();
        App.Host.Stop();
        // Délai court : si Windows tarde à libérer le lecteur, il le retirera à la fin du programme.
        _explorer?.DisconnectAsync().Wait(TimeSpan.FromSeconds(2));
        Application.Current.Shutdown();
    }

    void OnBack(object sender, RoutedEventArgs e) => GoHome();
    void OnSettings(object sender, RoutedEventArgs e) => Go(new SettingsPage());
    void OnClearTransfers(object sender, RoutedEventArgs e) => App.Transfers.ClearFinished();
    void OnCancelTransfer(object sender, RoutedEventArgs e) => ((Transfer)((Button)sender).DataContext).Cancel.Cancel();
}
