using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Windows;
using CloudDisk.Core;

namespace CloudDisk.App;

public partial class App : Application
{
    public static Config Config { get; private set; } = null!;
    public static X509Certificate2 Identity { get; private set; } = null!;
    public static HostService Host { get; private set; } = null!;
    public static MainWindow? Shell { get; private set; }
    public static Transfers Transfers { get; } = new();

    /// <summary>Copies temporaires des fichiers ouverts directement depuis le PC distant.</summary>
    public static string OpenedFiles => Path.Combine(Config.Folder, "ouverts");

    /// <summary>Mode développement (CLOUDDISK_DEV=1) : écoute sur ce PC seulement, sans toucher au pare-feu.</summary>
    static IPAddress? ListenOn => Environment.GetEnvironmentVariable("CLOUDDISK_DEV") == "1" ? IPAddress.Loopback : null;

    /// <summary>Signale à l'installateur que CloudDisk est ouvert. Même nom que dans CloudDisk.iss.</summary>
    static readonly Mutex Running = new(false, "CloudDisk-en-cours");
    /// <summary>Avant une mise à jour : l'installateur ne doit pas demander de fermer CloudDisk, qui se ferme déjà.</summary>
    public static void ReleaseInstallerLock() => Running.Dispose();
    Mutex? _single;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        var folder = Environment.GetEnvironmentVariable("CLOUDDISK_DATA")
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CloudDisk");
        var id = "CloudDisk-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(folder.ToLowerInvariant())))[..16];
        var show = new EventWaitHandle(false, EventResetMode.AutoReset, id + "-show");
        _single = new Mutex(true, id, out var first);
        if (!first)
        {
            show.Set(); // CloudDisk est déjà ouvert : on affiche sa fenêtre.
            Shutdown();
            return;
        }

        try
        {
            Config = new Config(folder);
            Identity = Core.Identity.LoadOrCreate(folder);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or CryptographicException)
        {
            MessageBox.Show("CloudDisk ne peut pas lire ses données dans :\n" + folder + "\n\nVérifiez que ce dossier est accessible, puis réessayez.", "CloudDisk");
            Shutdown();
            return;
        }
        ThemeMode = new ThemeMode(Config.Read(d => d.Theme));
        try { if (Directory.Exists(OpenedFiles)) DeleteOpenedFiles(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { /* Encore ouvert dans un logiciel. */ }

        _ = Running; // Créé au démarrage, et non à la première utilisation.
        var journal = new Journal(folder);
        DispatcherUnhandledException += (_, args) =>
        {
            journal.Write("Erreur interne", detail: args.Exception.GetType().Name + " " + args.Exception.Message);
            MessageDialog.Info("Un problème inattendu est survenu", "L'action n'a pas pu se terminer. Vous pouvez réessayer.");
            args.Handled = true;
        };
        Host = new HostService(Config, Identity, journal, AskOwnerAsync);
        Shell = new MainWindow();
        Shell.Show();
        ThreadPool.RegisterWaitForSingleObject(show, (_, _) => Dispatcher.Invoke(Shell.Reveal), null, Timeout.Infinite, false);
    }

    static void DeleteOpenedFiles()
    {
        foreach (var file in Directory.EnumerateFiles(OpenedFiles, "*", SearchOption.AllDirectories)) File.SetAttributes(file, FileAttributes.Normal);
        Directory.Delete(OpenedFiles, true);
    }

    /// <summary>Active le partage et crée un code. Renvoie faux si le réseau ne le permet pas.</summary>
    public static bool StartSharing()
    {
        try { Host.Start(ListenOn); }
        catch (System.Net.Sockets.SocketException)
        {
            MessageDialog.Info("Le partage n'a pas pu démarrer", "Un autre logiciel utilise peut-être déjà le réseau de la même façon. Redémarrez l'ordinateur, puis réessayez.");
            return false;
        }
        Host.NewCode();
        return true;
    }

    Task<Dictionary<string, Rights>?> AskOwnerAsync(AccessRequest request, CancellationToken ct) => Dispatcher.InvokeAsync(() =>
    {
        if (ct.IsCancellationRequested) return null;
        var dialog = new RightsDialog(request.DeviceName, [], isRequest: true) { Topmost = true };
        using var closing = ct.Register(() => Dispatcher.BeginInvoke(dialog.Close));
        System.Media.SystemSounds.Exclamation.Play();
        return dialog.ShowDialog() == true ? dialog.Result : null;
    }).Task;

    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        base.OnSessionEnding(e);
        Shell?.Quit(); // Ne jamais retarder l'arrêt de Windows.
    }
}
