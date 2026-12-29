using CloudDisk.Core;
using Fsp;
using Microsoft.Win32;

namespace CloudDisk.Drive;

/// <summary>Lecteur Windows (« Z: ») qui montre les fichiers d'un PC distant, selon les droits qu'il accorde.</summary>
public sealed class RemoteDrive : IDisposable
{
    readonly FileSystemHost _host;
    int _disposed;

    /// <summary>Lettre du lecteur, par exemple « Z: ».</summary>
    public string Letter { get; }

    /// <summary>Vrai si WinFsp est installé sur ce PC.</summary>
    public static bool IsAvailable
    {
        get
        {
            using var key = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry32).OpenSubKey(@"SOFTWARE\WinFsp");
            return key?.GetValue("InstallDir") is string folder && Directory.Exists(folder);
        }
    }

    RemoteDrive(FileSystemHost host, string letter) => (_host, Letter) = (host, letter);

    /// <summary>
    /// Monte le lecteur sur la lettre voulue, ou sur une autre si elle est prise.
    /// Il disparaît de lui-même quand la connexion se termine.
    /// </summary>
    /// <param name="allowPrograms">Permet de lancer des programmes depuis le lecteur, sans l'avertissement « provenant d'Internet ».</param>
    public static RemoteDrive Mount(RemotePc pc, char preferred = 'Z', bool allowPrograms = false)
    {
        var used = DriveInfo.GetDrives().Select(d => char.ToUpperInvariant(d.Name[0])).ToHashSet();
        // De Z vers D : les lettres A à C sont réservées par l'usage.
        var letters = Enumerable.Range('D', 'Z' - 'D' + 1).Reverse().Select(c => (char)c).Prepend(char.ToUpperInvariant(preferred)).Where(c => !used.Contains(c));
        foreach (var letter in letters)
        {
            var host = new FileSystemHost(new RemoteFileSystem(pc, allowPrograms))
            {
                SectorSize = 4096,
                SectorsPerAllocationUnit = 1,
                MaxComponentLength = 255,
                VolumeCreationTime = (ulong)DateTime.UtcNow.ToFileTimeUtc(),
                VolumeSerialNumber = (uint)Random.Shared.Next(1, int.MaxValue),
                // Pas de cache d'écriture : il annoncerait « enregistré » avant l'envoi, et une coupure perdrait des données en silence.
                FileInfoTimeout = 1000,
                SecurityTimeout = 1000,
                PostCleanupWhenModifiedOnly = true,
                DirInfoTimeout = 1000,
                VolumeInfoTimeout = 1000,
                CaseSensitiveSearch = false,
                CasePreservedNames = true,
                UnicodeOnDisk = true,
                PersistentAcls = true,
                FileSystemName = "CloudDisk",
            };
            if (host.Mount(letter + ":") < 0)
            {
                host.Dispose(); // Lettre prise entre-temps, par exemple par une clé USB.
                continue;
            }
            var drive = new RemoteDrive(host, letter + ":");
            // Dans un autre thread : la coupure peut être constatée par une opération du lecteur lui-même.
            pc.Closed += () => Task.Run(drive.Dispose);
            if (!pc.IsConnected) drive.Dispose();
            return drive;
        }
        throw new CloudDiskException(Err.Io);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0) _host.Dispose();
    }
}
