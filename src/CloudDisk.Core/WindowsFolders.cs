using System.Runtime.InteropServices;

namespace CloudDisk.Core;

public static partial class WindowsFolders
{
    static readonly (string Name, string Id)[] Known =
    [
        ("Bureau", "B4BFCC3A-DB2C-424C-B029-7FE99A87C641"),
        ("Documents", "FDD39AD0-238F-46AF-ADB4-6C85480369C7"),
        ("Téléchargements", "374DE290-123F-4565-9164-39C4925E467B"),
        ("Images", "33E28130-4E1E-4676-835A-98395C3BC3BB"),
        ("Musique", "4BD8D571-6D19-48D3-BE97-422220080E43"),
        ("Objets 3D", "31C0DD25-9439-4F12-BF41-7FF4EDA38722"),
        ("Vidéos", "18989B1D-99B5-455B-841C-AB7C74E4DDFC"),
    ];

    /// <summary>Dossiers standards existants, à leur emplacement réel (même redirigés).</summary>
    public static List<(string Name, string Path)> Detect() =>
        Known.Select(k => (k.Name, Path: KnownPath(new Guid(k.Id)))).Where(k => Directory.Exists(k.Path)).ToList()!;

    static string? KnownPath(Guid id)
    {
        var result = SHGetKnownFolderPath(id, 0, 0, out var pointer);
        try { return result == 0 ? Marshal.PtrToStringUni(pointer) : null; }
        finally { Marshal.FreeCoTaskMem(pointer); }
    }

    /// <summary>Raison de refuser ce dossier au partage, ou null s'il est acceptable.</summary>
    public static string? WhyNotShareable(string path)
    {
        var full = Path.GetFullPath(path).TrimEnd('\\') + "\\";
        Environment.SpecialFolder[] system =
        [
            Environment.SpecialFolder.Windows, Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86,
            Environment.SpecialFolder.CommonApplicationData, Environment.SpecialFolder.ApplicationData, Environment.SpecialFolder.LocalApplicationData,
        ];
        foreach (var folder in system)
        {
            var s = Environment.GetFolderPath(folder).TrimEnd('\\') + "\\";
            if (s.Length > 1 && (full.StartsWith(s, StringComparison.OrdinalIgnoreCase) || s.StartsWith(full, StringComparison.OrdinalIgnoreCase)))
                return "Ce dossier contient des fichiers de Windows ou des données privées de vos logiciels. Choisissez un dossier plus précis, par exemple un dossier de Documents.";
        }
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var users = Path.GetDirectoryName(profile) + "\\";
        if (full.StartsWith(users, StringComparison.OrdinalIgnoreCase)
            && !full.StartsWith(profile + "\\", StringComparison.OrdinalIgnoreCase)
            && !full.StartsWith(users + "Public\\", StringComparison.OrdinalIgnoreCase))
            return "Ce dossier appartient à un autre utilisateur de cet ordinateur.";
        return null;
    }

    [LibraryImport("shell32.dll")]
    private static partial int SHGetKnownFolderPath(in Guid id, uint flags, nint token, out nint path);
}