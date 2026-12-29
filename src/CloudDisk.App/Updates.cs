using System.Diagnostics;
using System.Reflection;
using CloudDisk.Core;

namespace CloudDisk.App;

/// <summary>Mises à jour de CloudDisk. Absentes si l'application a été compilée sans dépôt ni clé publique.</summary>
static class Updates
{
    static readonly Updater? Source = Create();

    public static Version Current { get; } = Assembly.GetExecutingAssembly().GetName().Version!;
    public static bool IsAvailable => Source is not null;

    static string Setting(string name) =>
        Assembly.GetExecutingAssembly().GetCustomAttributes<AssemblyMetadataAttribute>().FirstOrDefault(a => a.Key == name)?.Value ?? "";

    static Updater? Create()
    {
        // L'adresse peut être changée pour un essai : la signature reste exigée.
        var url = Environment.GetEnvironmentVariable("CLOUDDISK_UPDATE_URL")
            ?? (Setting("UpdateRepository") is { Length: > 0 } repository ? $"https://github.com/{repository}/releases" : null);
        var key = Setting("UpdatePublicKey");
        return url is null || key.Length == 0 ? null : new Updater(url, Convert.FromBase64String(key), Assembly.GetExecutingAssembly().GetName().Version!);
    }

    public static Task<Release?> CheckAsync() => Source!.CheckAsync();

    /// <summary>Télécharge, vérifie et lance l'installateur, puis ferme CloudDisk. Il se rouvre à la fin.</summary>
    public static async Task InstallAsync(Release release, Action<long, long> progress)
    {
        var folder = Path.Combine(App.Config.Folder, "mise-a-jour");
        if (Directory.Exists(folder)) Directory.Delete(folder, true); // Installateur de la mise à jour précédente.
        using var installer = await Source!.DownloadAsync(release, folder, progress);
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles) + "\\";
        var forEveryone = Environment.ProcessPath!.StartsWith(programFiles, StringComparison.OrdinalIgnoreCase);
        App.ReleaseInstallerLock();
        // Pas de « runas » : l'installateur demande lui-même les droits, et peut ainsi rouvrir CloudDisk sans eux.
        Process.Start(new ProcessStartInfo(installer.Name, "/SILENT /NORESTART /RELANCER=1" + (forEveryone ? "" : " /CURRENTUSER")) { UseShellExecute = true });
        App.Shell!.Quit();
    }
}
