using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace CloudDisk.Core;

/// <summary>Empêche toute sortie des dossiers partagés.</summary>
public static partial class PathGuard
{
    static readonly HashSet<string> Reserved = new(
        ((string[])["CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$"])
        .Concat("123456789¹²³".SelectMany(d => new[] { "COM" + d, "LPT" + d })), StringComparer.OrdinalIgnoreCase);
    static readonly char[] InvalidChars = Path.GetInvalidFileNameChars();

    /// <summary>Vrai pour un nom simple : ni séparateur, ni « .. », ni flux NTFS, ni nom réservé de Windows.</summary>
    public static bool IsValidName(string? name) =>
        !string.IsNullOrEmpty(name) && name.Length <= 255
        && name.IndexOfAny(InvalidChars) < 0
        && !name.EndsWith('.') && !name.EndsWith(' ')
        && !Reserved.Contains(name.Split('.')[0].TrimEnd());

    /// <summary>Découpe « /Partage/a/b » en refusant tout élément invalide.</summary>
    public static string[] Split(string? path)
    {
        var parts = (path ?? "").Split('/', StringSplitOptions.RemoveEmptyEntries);
        return parts.All(IsValidName) ? parts : throw new CloudDiskException(Err.BadPath);
    }

    /// <summary>Ouvre un fichier existant, après contrôle de son emplacement réel.</summary>
    public static SafeFileHandle OpenFile(string root, string path, FileAccess access = FileAccess.Read)
    {
        // Le contrôle porte sur le handle déjà ouvert : rien ne peut changer entre la vérification et la lecture.
        var handle = File.OpenHandle(path, FileMode.Open, access, FileShare.ReadWrite | FileShare.Delete, FileOptions.Asynchronous);
        try { EnsureInside(root, handle); return handle; }
        catch { handle.Dispose(); throw; }
    }

    /// <summary>Ouvre un dossier et contrôle son emplacement réel. Tant que le handle est ouvert, il ne peut pas être remplacé.</summary>
    public static SafeFileHandle OpenFolder(string root, string path)
    {
        var handle = OpenFolder(path);
        try { EnsureInside(root, handle); return handle; }
        catch { handle.Dispose(); throw; }
    }

    /// <summary>Lève une exception si l'élément est hors du dossier partagé, protégé, ou utilisé par un logiciel.</summary>
    public static void EnsureDeletable(string root, string path)
    {
        const uint delete = 0x10000, shareAll = 7;
        using var handle = Open(path, delete, shareAll);
        EnsureInside(root, handle);
    }

    static SafeFileHandle OpenFolder(string path)
    {
        const uint listDirectory = 1, shareReadWrite = 3;
        return Open(path, listDirectory, shareReadWrite);
    }

    static SafeFileHandle Open(string path, uint access, uint share)
    {
        const uint openExisting = 3, backupSemantics = 0x02000000;
        var full = Path.GetFullPath(path);
        var extended = full.StartsWith(@"\\?\") ? full : full.StartsWith(@"\\") ? @"\\?\UNC\" + full[2..] : @"\\?\" + full;
        var handle = CreateFileW(extended, access, share, 0, openExisting, backupSemantics, 0);
        if (!handle.IsInvalid) return handle;
        var error = Marshal.GetLastPInvokeError();
        handle.Dispose();
        throw error switch
        {
            2 or 3 => new DirectoryNotFoundException(),
            5 => new UnauthorizedAccessException(),
            _ => new IOException(new Win32Exception(error).Message, unchecked((int)0x80070000) | error),
        };
    }

    static void EnsureInside(string root, SafeFileHandle handle)
    {
        using var rootHandle = OpenFolder(root);
        var realRoot = FinalPath(rootHandle).TrimEnd('\\');
        var real = FinalPath(handle).TrimEnd('\\');
        if (!real.Equals(realRoot, StringComparison.OrdinalIgnoreCase) && !real.StartsWith(realRoot + "\\", StringComparison.OrdinalIgnoreCase))
            throw new CloudDiskException(Err.BadPath);
    }

    static string FinalPath(SafeFileHandle handle)
    {
        var buffer = new char[32768];
        var length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Length, 0);
        return length > 0 && length < buffer.Length ? new string(buffer, 0, (int)length) : throw new CloudDiskException(Err.BadPath);
    }

    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeFileHandle CreateFileW(string name, uint access, uint share, nint security, uint creation, uint flags, nint template);

    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint GetFinalPathNameByHandleW(SafeFileHandle handle, [Out] char[] path, uint size, uint flags);
}