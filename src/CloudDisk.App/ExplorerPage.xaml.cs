using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using CloudDisk.Core;
using CloudDisk.Drive;

namespace CloudDisk.App;

public partial class ExplorerPage : UserControl
{
    public sealed record Crumb(string Name, string Path);

    public sealed class Row(Entry entry, string path)
    {
        public string Name => entry.Name;
        public string Path => path;
        public bool IsFolder => entry.IsFolder;
        public long Size => entry.Size;
        public string Extension { get; } = System.IO.Path.GetExtension(entry.Name).TrimStart('.').ToLowerInvariant();
        public string TypeText => IsFolder ? "Dossier" : Extension.Length > 0 ? "Fichier " + Extension.ToUpperInvariant() : "Fichier";
        public string SizeText => IsFolder ? "" : Texts.Size(entry.Size);
        public string DateText => entry.Modified.ToLocalTime().ToString("dd/MM/yyyy HH:mm");
        public string Glyph => IsFolder ? "\uE8B7" : Extension switch
        {
            "jpg" or "jpeg" or "png" or "gif" or "bmp" or "webp" or "heic" => "\uEB9F",
            "mp3" or "wav" or "flac" or "m4a" or "ogg" => "\uE8D6",
            "mp4" or "mkv" or "avi" or "mov" or "webm" => "\uE8B2",
            _ => "\uE8A5",
        };
        /// <summary>Un programme peut agir sur le PC : on prévient avant de l'ouvrir.</summary>
        public bool IsProgram => Extension is "exe" or "msi" or "bat" or "cmd" or "com" or "scr" or "ps1" or "vbs" or "js" or "jar" or "lnk" or "reg" or "hta" or "url" or "msix" or "appx" or "wsf" or "pif" or "cpl";
    }

    RemotePc _pc;
    RemoteDrive? _drive;
    Task _mounting = Task.CompletedTask;
    bool _leaving;
    readonly ObservableCollection<Row> _rows = [];
    CancellationTokenSource _loading = new();
    string _path = "/";
    bool _searching;
    Rights _rights = Rights.Read;

    public ExplorerPage(RemotePc pc)
    {
        InitializeComponent();
        Files.ItemsSource = _rows;
        Files.View = (GridView)Resources["ListLayout"];
        _pc = pc;
        Attach();
        Tree.Items.Add(TreeFolder(pc.Host.Name, "/"));
        ((TreeViewItem)Tree.Items[0]).IsExpanded = true;
        _ = LoadAsync("/");
        System.Net.NetworkInformation.NetworkChange.NetworkAddressChanged += OnNetworkChanged;
    }

    long _seekUntil;
    bool _seeking;

    void OnNetworkChanged(object? sender, EventArgs e) => Dispatcher.BeginInvoke(SeekCableAsync);

    /// <summary>Un câble vient peut-être d'être branché. Windows met jusqu'à une minute à lui donner une adresse, sur chaque PC.</summary>
    async Task SeekCableAsync()
    {
        _seekUntil = Environment.TickCount64 + 75_000;
        if (_seeking) return;
        _seeking = true;
        try
        {
            while (!_leaving && Environment.TickCount64 < _seekUntil)
            {
                await Task.Delay(3000);
                var pc = _pc;
                if (_leaving || !await Task.Run(() => pc.UseFasterLinkAsync(App.Identity))) continue;
                App.Shell?.Notify("Câble détecté : CloudDisk l'utilise maintenant, sans interrompre vos copies.");
                return;
            }
        }
        finally { _seeking = false; }
    }

    public bool IsConnected => _pc.IsConnected;

    /// <summary>Ferme la connexion et attend que le lecteur ait disparu.</summary>
    public async Task DisconnectAsync()
    {
        _leaving = true;
        System.Net.NetworkInformation.NetworkChange.NetworkAddressChanged -= OnNetworkChanged;
        await _pc.DisposeAsync();
        if (_drive is { } drive) await Task.Run(drive.Dispose).ConfigureAwait(false); // Quitter attend cette tâche depuis l'interface.
    }

    void Attach()
    {
        var pc = _pc;
        void Closed() => Dispatcher.BeginInvoke(() =>
        {
            if (pc != _pc || _leaving) return;
            DriveButton.Visibility = Visibility.Collapsed;
            ShowLost("La connexion avec l'ordinateur distant est coupée.");
            if (App.Shell is { IsVisible: false } shell) shell.Notify($"La connexion avec {pc.Host.Name} est coupée. Ouvrez CloudDisk pour vous reconnecter.");
        });
        pc.Closed += Closed;
        if (!pc.IsConnected) Closed();
        Lost.Visibility = Visibility.Collapsed;
        _mounting = MountAsync(pc);
    }

    /// <summary>Recrée le lecteur pour appliquer les réglages sans couper la connexion.</summary>
    public void ApplyDriveSettings() => _mounting = RemountAsync(_mounting);

    async Task RemountAsync(Task previous)
    {
        await previous;
        if (_leaving || !_pc.IsConnected) return;
        DriveButton.Visibility = Visibility.Collapsed;
        if (_drive is { } drive) await Task.Run(drive.Dispose);
        _drive = null;
        await MountAsync(_pc);
    }

    async Task MountAsync(RemotePc pc)
    {
        var (enabled, letter, programs) = App.Config.Read(d => (d.DriveEnabled, d.DriveLetter, d.DriveAllowsPrograms));
        if (!enabled || !RemoteDrive.IsAvailable) return;
        try
        {
            var drive = await Task.Run(() => RemoteDrive.Mount(pc, letter, programs));
            if (pc != _pc || !pc.IsConnected) return; // Le lecteur s'est déjà retiré avec la connexion.
            _drive = drive;
            DriveButton.Content = $"Ouvrir {drive.Letter} dans Windows";
            DriveButton.Visibility = Visibility.Visible;
        }
        catch (Exception e)
        {
            // Sans lecteur, l'explorateur de CloudDisk reste utilisable.
            new Journal(App.Config.Folder).Write("Lecteur indisponible", detail: e.GetType().Name + " " + e.Message);
            MessageDialog.Info("Le lecteur n'a pas pu être créé", "Vous pouvez tout de même utiliser les fichiers dans cette fenêtre.");
        }
    }

    void OnOpenDrive(object sender, RoutedEventArgs e)
    {
        if (_drive is { } drive) Process.Start(new ProcessStartInfo("explorer.exe", drive.Letter + "\\"));
    }

    void ShowLost(string text)
    {
        LostText.Text = text;
        Lost.Visibility = Visibility.Visible;
        UpdateButtons();
    }

    // ---- Navigation ----

    async Task LoadAsync(string path)
    {
        var ct = Restart();
        _path = path;
        _searching = false;
        _rights = Rights.Read;
        var name = _pc.Host.Name;
        var crumbs = new List<Crumb> { new(name, "/") };
        foreach (var part in path.Split('/', StringSplitOptions.RemoveEmptyEntries)) crumbs.Add(new(part, crumbs[^1].Path.TrimEnd('/') + "/" + part));
        Crumbs.ItemsSource = crumbs;
        await FillAsync(async () =>
        {
            long offset = 0;
            for (var more = true; more;)
            {
                (var entries, var received, more, _rights) = await _pc.ListAsync(path, offset, ct);
                ct.ThrowIfCancellationRequested();
                offset += received;
                foreach (var e in entries) _rows.Add(new Row(e, path.TrimEnd('/') + "/" + e.Name));
                Status.Text = Count(_rows.Count) + (more ? ", chargement de la suite…" : "");
            }
        });
    }

    async Task SearchAsync()
    {
        var text = SearchText.Text.Trim();
        if (text.Length == 0) { await LoadAsync(_path); return; }
        if (_path == "/")
        {
            Status.Text = "Ouvrez d'abord un dossier : la recherche se fait dans le dossier affiché.";
            return;
        }
        var ct = Restart();
        _searching = true;
        await FillAsync(async () =>
        {
            Status.Text = "Recherche…";
            var (entries, more) = await _pc.SearchAsync(_path, text, ct);
            ct.ThrowIfCancellationRequested();
            foreach (var e in entries) _rows.Add(new Row(e, e.Path!));
            Status.Text = $"Recherche de « {text} » : {Count(_rows.Count)}" + (more ? ". Seuls les premiers résultats sont affichés, précisez votre recherche." : "");
        });
    }

    CancellationToken Restart()
    {
        _loading.Cancel();
        _loading = new();
        return _loading.Token;
    }

    async Task FillAsync(Func<Task> fill)
    {
        _rows.Clear();
        Status.Text = "Chargement…";
        UpdateButtons();
        try { await fill(); }
        catch (OperationCanceledException) { return; }
        catch (CloudDiskException e) { Status.Text = Texts.Error(e); }
        UpdateButtons();
    }

    static string Count(int n) => n switch { 0 => "aucun élément", 1 => "1 élément", _ => $"{n} éléments" };

    TreeViewItem TreeFolder(string name, string path)
    {
        var item = new TreeViewItem { Header = name, Tag = path };
        item.Items.Add(new TreeViewItem { Header = "Chargement…" });
        item.Expanded += async (_, e) =>
        {
            e.Handled = true;
            if (item.Items.Count != 1 || ((TreeViewItem)item.Items[0]).Tag is not null) return;
            try
            {
                var folders = new List<Entry>();
                long offset = 0;
                for (var more = true; more;)
                {
                    (var entries, var received, more, _) = await _pc.ListAsync(path, offset);
                    offset += received;
                    folders.AddRange(entries.Where(x => x.IsFolder));
                    if (entries.Any(x => !x.IsFolder)) break; // Les dossiers viennent toujours en premier.
                }
                item.Items.Clear();
                foreach (var f in folders) item.Items.Add(TreeFolder(f.Name, path.TrimEnd('/') + "/" + f.Name));
            }
            catch (CloudDiskException) { item.IsExpanded = false; }
        };
        return item;
    }

    /// <summary>Recharge un dossier de l'arborescence après un changement.</summary>
    void ResetTree(string path)
    {
        TreeViewItem? Find(ItemCollection items) => items.OfType<TreeViewItem>().Select(i => (string?)i.Tag == path ? i : Find(i.Items)).FirstOrDefault(i => i is not null);
        if (Find(Tree.Items) is not { } item) return;
        var open = item.IsExpanded;
        item.IsExpanded = false;
        item.Items.Clear();
        item.Items.Add(new TreeViewItem { Header = "Chargement…" });
        item.IsExpanded = open;
    }

    // ---- Boutons ----

    List<Row> Selected => Files.SelectedItems.Cast<Row>().ToList();

    void UpdateButtons()
    {
        var count = Files.SelectedItems.Count;
        var online = _pc.IsConnected;
        var inside = _path != "/"; // À la racine, on voit les partages eux-mêmes : ils ne se modifient pas.
        OpenButton.IsEnabled = MenuOpen.IsEnabled = online && count == 1;
        DownloadButton.IsEnabled = MenuDownload.IsEnabled = online && count > 0;
        UpdateButton.IsEnabled = MenuUpdate.IsEnabled = online && Selected is [{ IsFolder: true }];
        SpeedButton.IsEnabled = online && !_testing;
        NewFolderButton.IsEnabled = MenuNewFolder.IsEnabled = online && inside && !_searching && _rights.HasFlag(Rights.Write);
        RenameButton.IsEnabled = MenuRename.IsEnabled = online && inside && count == 1 && _rights.HasFlag(Rights.Write);
        DeleteButton.IsEnabled = MenuDelete.IsEnabled = online && inside && count > 0 && _rights.HasFlag(Rights.Delete);
        MenuProperties.IsEnabled = count == 1;
        Up.IsEnabled = online && (inside || _searching);
        SearchButton.IsEnabled = online;
    }

    void OnSelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateButtons();
    async void OnTreeSelected(object sender, RoutedPropertyChangedEventArgs<object> e) { if (e.NewValue is TreeViewItem { Tag: string path }) await LoadAsync(path); }
    async void OnCrumb(object sender, RoutedEventArgs e) => await LoadAsync(((Crumb)((Button)sender).DataContext).Path);
    async void OnUp(object sender, RoutedEventArgs e) => await UpAsync();
    async void OnRefresh(object sender, RoutedEventArgs e) => await ReloadAsync();
    async void OnSearch(object sender, RoutedEventArgs e) => await SearchAsync();
    async void OnSearchKey(object sender, KeyEventArgs e) { if (e.Key == Key.Enter) await SearchAsync(); }
    async void OnOpen(object sender, RoutedEventArgs e) => await OpenAsync();

    async void OnDoubleClick(object sender, MouseButtonEventArgs e)
    {
        // Ignorer un double-clic sur un en-tête de colonne ou dans le vide.
        if (e.ChangedButton == MouseButton.Left && ItemsControl.ContainerFromElement(Files, (DependencyObject)e.OriginalSource) is ListViewItem) await OpenAsync();
    }

    async void OnFilesKey(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Enter when OpenButton.IsEnabled: e.Handled = true; await OpenAsync(); break;
            case Key.Back when Up.IsEnabled: e.Handled = true; await UpAsync(); break;
            case Key.F2 when RenameButton.IsEnabled: e.Handled = true; await RenameAsync(); break;
            case Key.Delete when DeleteButton.IsEnabled: e.Handled = true; await DeleteAsync(); break;
            case Key.F5: e.Handled = true; await ReloadAsync(); break;
        }
    }

    Task UpAsync()
    {
        if (_searching) return LoadAsync(_path);
        var parent = _path[..Math.Max(1, _path.LastIndexOf('/'))];
        return LoadAsync(parent);
    }

    Task ReloadAsync() => _searching ? SearchAsync() : LoadAsync(_path);

    void OnLayout(object sender, RoutedEventArgs e)
    {
        var icons = Files.View is not null;
        Files.View = icons ? null : (GridView)Resources["ListLayout"];
        Files.ItemTemplate = icons ? (DataTemplate)Resources["IconTemplate"] : null;
        Files.ItemsPanel = (ItemsPanelTemplate)Resources[icons ? "IconPanel" : "ListPanel"];
        ScrollViewer.SetHorizontalScrollBarVisibility(Files, icons ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto);
        LayoutButton.Content = icons ? "Afficher en liste" : "Afficher en icônes";
    }

    // ---- Actions ----

    async Task OpenAsync()
    {
        if (Selected is not [var row]) return;
        if (row.IsFolder) { await LoadAsync(row.Path); return; }
        if (row.IsProgram && !MessageDialog.Confirm($"Ouvrir le programme « {row.Name} » ?", "Un programme peut modifier votre ordinateur. Ne l'ouvrez que si vous savez ce qu'il fait et si vous faites confiance à la personne qui le partage.", "Ouvrir")) return;
        var folder = Path.Combine(App.OpenedFiles, Guid.NewGuid().ToString("N"));
        if (await App.Transfers.DownloadAsync(_pc, row.Path, folder) is not { } file) return;
        // Les modifications ne reviendraient pas sur le PC distant : la copie est donc en lecture seule.
        File.SetAttributes(file, FileAttributes.ReadOnly);
        try { Process.Start(new ProcessStartInfo(file) { UseShellExecute = true }); }
        catch (Win32Exception) { MessageDialog.Info("Ce fichier ne peut pas s'ouvrir", "Aucun logiciel de votre ordinateur ne sait l'ouvrir. Vous pouvez tout de même le copier sur ce PC."); }
    }

    bool _testing;

    async void OnSpeed(object sender, RoutedEventArgs e)
    {
        if (App.Transfers.AnyActive) { MessageDialog.Info("Une copie est en cours", "Attendez la fin de la copie : elle fausserait la mesure."); return; }
        var pc = _pc;
        var label = SpeedButton.Content;
        (_testing, SpeedButton.IsEnabled, SpeedButton.Content) = (true, false, "Test en cours, 10 secondes…");
        try
        {
            var (network, disk) = await Task.Run(() => SpeedTest.RunAsync(pc, Path.GetTempPath(), default));
            MessageDialog.Info("Vitesse entre les deux ordinateurs", Texts.Speed(network, disk, pc.IsWireless));
        }
        catch (CloudDiskException error)
        {
            MessageDialog.Info("Le test n'a pas abouti", error.Code == Err.Protocol ? "Mettez CloudDisk à jour sur l'autre ordinateur, puis réessayez." : Texts.Error(error));
        }
        finally { (_testing, SpeedButton.IsEnabled, SpeedButton.Content) = (false, _pc.IsConnected, label); }
    }

    async void OnDownload(object sender, RoutedEventArgs e)
    {
        var rows = Selected;
        var picker = new Microsoft.Win32.OpenFolderDialog { Title = "Où copier les fichiers sur cet ordinateur ?" };
        if (rows.Count == 0 || picker.ShowDialog() != true) return;
        var pc = _pc;
        await Task.WhenAll(rows.Select(row => row.IsFolder
            ? App.Transfers.DownloadFolderAsync(pc, row.Path, picker.FolderName)
            : App.Transfers.DownloadAsync(pc, row.Path, picker.FolderName)));
    }

    async void OnUpdate(object sender, RoutedEventArgs e)
    {
        if (Selected is not [{ IsFolder: true } row]) return;
        var picker = new Microsoft.Win32.OpenFolderDialog { Title = $"Où se trouve votre copie de « {row.Name} » ?" };
        if (picker.ShowDialog() != true) return;
        var pc = _pc;
        // On peut montrer la copie elle-même, ou le dossier qui la contient.
        var parent = row.Name.Equals(Path.GetFileName(picker.FolderName), StringComparison.OrdinalIgnoreCase) ? Path.GetDirectoryName(picker.FolderName)! : picker.FolderName;
        var copy = Path.Combine(parent, row.Name);
        if (!Directory.Exists(copy)) { MessageDialog.Info("Copie introuvable", $"Il n'y a pas de dossier « {row.Name} » dans {parent}.\nPour une première copie, utilisez « Transfert rapide vers ce PC »."); return; }
        if (MessageDialog.Confirm("Mettre à jour cette copie ?", $"{copy}\n\nLes fichiers plus récents sur l'autre ordinateur remplaceront les vôtres. Fermez d'abord le jeu ou le programme.\n\n"
            + "Vos fichiers plus récents ici, comme des sauvegardes, et ceux qui n'existent que sur ce PC sont gardés.", "Mettre à jour la copie"))
            await App.Transfers.DownloadFolderAsync(pc, row.Path, parent, update: true);
    }

    /// <summary>Exécute une action sur le PC distant, puis recharge l'affichage.</summary>
    async Task DoAsync(string failure, Func<Task> action)
    {
        var folder = _path;
        string? problem = null;
        try { await action(); }
        catch (CloudDiskException e) { problem = Texts.Error(e); }
        ResetTree(folder);
        if (_path == folder) await ReloadAsync();
        if (problem is not null) MessageDialog.Info(failure, problem);
    }

    async void OnNewFolder(object sender, RoutedEventArgs e)
    {
        if (MessageDialog.Prompt("Nouveau dossier", "Nom du dossier :", "Créer", "Nouveau dossier") is { } name)
            await DoAsync("Le dossier n'a pas été créé", () => _pc.CreateFolderAsync(_path, name));
    }

    async void OnRename(object sender, RoutedEventArgs e) => await RenameAsync();

    async Task RenameAsync()
    {
        if (Selected is not [var row]) return;
        if (MessageDialog.Prompt("Renommer", $"Nouveau nom de « {row.Name} » :", "Renommer", row.Name) is { } name && name != row.Name)
            await DoAsync("L'élément n'a pas été renommé", () => _pc.RenameAsync(row.Path, name));
    }

    async void OnDelete(object sender, RoutedEventArgs e) => await DeleteAsync();

    async Task DeleteAsync()
    {
        var rows = Selected;
        var what = rows is [var one] ? $"« {one.Name} »" : $"ces {rows.Count} éléments";
        if (!MessageDialog.Confirm($"Supprimer {what} ?", "La suppression a lieu sur l'ordinateur distant. Les éléments vont dans sa corbeille lorsque c'est possible ; sinon, ils sont définitivement effacés.", "Supprimer")) return;
        await DoAsync("Tout n'a pas été supprimé", async () => { foreach (var row in rows) await _pc.DeleteAsync(row.Path); });
    }

    void OnProperties(object sender, RoutedEventArgs e)
    {
        if (Selected is [var row])
            MessageDialog.Info(row.Name, $"Type : {row.TypeText}\n" + (row.IsFolder ? "" : $"Taille : {row.SizeText} ({row.Size:N0} octets)\n") + $"Modifié le : {row.DateText}\nEmplacement : {row.Path}\nOrdinateur : {_pc.Host.Name}");
    }

    async void OnReconnect(object sender, RoutedEventArgs e)
    {
        Reconnect.IsEnabled = false;
        LostText.Text = "Reconnexion en cours…";
        try
        {
            _pc = await RemotePc.ResumeAsync(App.Identity, _pc.Host, default);
            AccessPage.Remember(_pc.Host);
            Attach();
            await LoadAsync(_path);
        }
        catch (CloudDiskException error) { ShowLost(Texts.Error(error)); }
        finally { Reconnect.IsEnabled = true; }
    }

    async void OnLeave(object sender, RoutedEventArgs e)
    {
        if (App.Transfers.AnyActive && !MessageDialog.Confirm("Arrêter les transferts ?", "Des copies sont en cours. Vous pourrez les reprendre en relançant la même copie vers le même dossier.", "Se déconnecter")) return;
        _loading.Cancel();
        await DisconnectAsync();
        App.Shell!.CloseExplorer();
    }
}
