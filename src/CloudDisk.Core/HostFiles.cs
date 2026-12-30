using System.Collections.Concurrent;
using System.IO.Enumeration;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace CloudDisk.Core;

/// <summary>Exécute les opérations demandées par un appareil. Chaque opération revérifie ses droits.</summary>
public sealed class HostFiles(Config config, Journal journal)
{
    const int MaxSearchResults = 500;
    static readonly byte[] Noise = RandomNumberGenerator.GetBytes(Wire.MaxBody);
    readonly ConcurrentDictionary<string, DateTime> _changed = new(StringComparer.OrdinalIgnoreCase);

    public async Task<Msg> HandleAsync(string fingerprint, Msg request, CancellationToken ct)
    {
        try
        {
            return request.Op switch
            {
                "stat" => Stat(fingerprint, request),
                "list" => List(fingerprint, request),
                "read" => await ReadAsync(fingerprint, request, ct),
                "speed" => Speed(fingerprint, request),
                "hashes" => await BlockHashesAsync(fingerprint, request, ct),
                "hash" => await HashAsync(fingerprint, request, ct),
                "search" => Search(fingerprint, request, ct),
                "mkdir" => MakeFolder(fingerprint, request),
                "create" => CreateFile(fingerprint, request),
                "write" => await WriteAsync(fingerprint, request, ct),
                "resize" => Change(fingerprint, request, file => RandomAccess.SetLength(file, request.Size)),
                "touch" => Change(fingerprint, request, file => File.SetLastWriteTimeUtc(file, new DateTime(request.Stamp, DateTimeKind.Utc))),
                "flush" => Change(fingerprint, request, RandomAccess.FlushToDisk),
                "move" => Move(fingerprint, request),
                "candelete" => CheckDelete(fingerprint, request),
                "rmdir" => RemoveEmptyFolder(fingerprint, request),
                "rename" => Rename(fingerprint, request),
                "delete" => Delete(fingerprint, request),
                _ => throw new CloudDiskException(Err.Protocol),
            };
        }
        catch (Exception e) when (e is not OperationCanceledException) { return new Msg { Error = Code(e) }; }
    }

    static string Code(Exception e) => e switch
    {
        CloudDiskException c => c.Code,
        FileNotFoundException or DirectoryNotFoundException => Err.NotFound,
        UnauthorizedAccessException => Err.Denied,
        IOException { HResult: unchecked((int)0x80070020) or unchecked((int)0x80070021) } => Err.Busy,
        IOException { HResult: unchecked((int)0x80070070) or unchecked((int)0x80070027) } => Err.Full,
        IOException { HResult: unchecked((int)0x80070091) } => Err.NotEmpty,
        ArgumentOutOfRangeException => Err.Protocol,
        IOException { HResult: unchecked((int)0x80070050) or unchecked((int)0x800700B7) } => Err.Exists,
        _ => Err.Io,
    };

    Device Authorized(string fingerprint) =>
        config.Read(d => d.Devices.Find(x => x.Fingerprint == fingerprint && x.AuthorizedUntil > DateTime.UtcNow))
        ?? throw new CloudDiskException(Err.NotAuthorized);

    /// <summary>Traduit un chemin reçu en chemin local, si l'appareil a les droits demandés.</summary>
    (string Root, string Path, Rights Rights, bool IsRoot) Resolve(string fingerprint, string? virtualPath, Rights needed)
    {
        var parts = PathGuard.Split(virtualPath);
        if (parts.Length == 0) throw new CloudDiskException(Err.Denied);
        var device = Authorized(fingerprint);
        var (share, rights) = config.Read(d =>
        {
            var s = d.Shares.Find(x => x.Name.Equals(parts[0], StringComparison.OrdinalIgnoreCase));
            return (s, s is null ? Rights.None : device.RightsOn(s));
        });
        // Un dossier interdit répond comme un dossier absent : son existence n'est pas révélée.
        if (share is null || !rights.HasFlag(Rights.Read)) throw new CloudDiskException(Err.NotFound);
        if (!rights.HasFlag(needed)) throw new CloudDiskException(Err.Denied);
        return (share.Path, Path.Combine([share.Path, .. parts[1..]]), rights, parts.Length == 1);
    }

    /// <summary>Un seul élément ; ou, pour la racine, la taille (Size) et la place libre (Offset) du disque partagé.</summary>
    Msg Stat(string fingerprint, Msg request)
    {
        if (PathGuard.Split(request.Path).Length == 0)
        {
            var device = Authorized(fingerprint);
            // Si les dossiers sont sur plusieurs disques, on montre le plus libre : sinon Windows refuserait à tort une copie.
            // Un disque vraiment plein est signalé pendant l'écriture.
            var disk = config.Read(d => d.Shares.Where(s => device.RightsOn(s).HasFlag(Rights.Read)).Select(s => Path.GetPathRoot(s.Path)).ToList())
                .Where(r => r is [_, ':', ..]).Distinct(StringComparer.OrdinalIgnoreCase).Select(r => new DriveInfo(r!)).Where(i => i.IsReady).MaxBy(i => i.AvailableFreeSpace);
            return disk is null ? new Msg() : new Msg { Size = disk.TotalSize, Offset = disk.AvailableFreeSpace };
        }
        var (root, path, rights, isRoot) = Resolve(fingerprint, request.Path, Rights.Read);
        using var pinned = PathGuard.OpenFolder(root, isRoot ? path : Path.GetDirectoryName(path)!);
        FileSystemInfo item = Directory.Exists(path) ? new DirectoryInfo(path) : new FileInfo(path);
        // Même règle que pour la liste d'un dossier : les éléments cachés n'apparaissent pas.
        if (!item.Exists || (!isRoot && (item.Attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0)) throw new CloudDiskException(Err.NotFound);
        return new Msg { Entries = [ToEntry(item)], Rights = rights };
    }

    Msg List(string fingerprint, Msg request)
    {
        List<Entry> all;
        var rights = Rights.Read;
        if (PathGuard.Split(request.Path).Length == 0)
        {
            var device = Authorized(fingerprint);
            all = config.Read(d => d.Shares.Where(s => device.RightsOn(s).HasFlag(Rights.Read)).ToList())
                .Select(s => new Entry(s.Name, true, 0, Directory.GetLastWriteTimeUtc(s.Path))).ToList();
        }
        else
        {
            (var root, var path, rights, _) = Resolve(fingerprint, request.Path, Rights.Read);
            using var pinned = PathGuard.OpenFolder(root, path);
            // shortcut: le dossier est relu à chaque page, à remplacer par un curseur si des dossiers dépassent ~50 000 éléments.
            all = new DirectoryInfo(path)
                .EnumerateFileSystemInfos("*", new EnumerationOptions { AttributesToSkip = FileAttributes.Hidden | FileAttributes.System })
                .Select(i => ToEntry(i)).ToList();
        }
        var page = all.OrderByDescending(e => e.IsFolder).ThenBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase)
            .Skip((int)Math.Clamp(request.Offset, 0, int.MaxValue)).Take(Wire.PageSize).ToList();
        return new Msg { Entries = page, More = request.Offset + page.Count < all.Count, Rights = rights };
    }

    static Entry ToEntry(FileSystemInfo info, string? path = null) =>
        new(info.Name, info is DirectoryInfo, info is FileInfo f ? f.Length : 0, info.LastWriteTimeUtc, path);

    async Task<Msg> ReadAsync(string fingerprint, Msg request, CancellationToken ct)
    {
        var (root, path, _, _) = Resolve(fingerprint, request.Path, Rights.Read);
        if (request.Offset < 0 || request.Count is < 0 or > Wire.MaxBody) throw new CloudDiskException(Err.Protocol);
        using var file = PathGuard.OpenFile(root, path);
        var buffer = GC.AllocateUninitializedArray<byte>(request.Count);
        var total = await FillAsync(file, buffer, request.Offset, ct);
        var answer = new Msg
        {
            Size = RandomAccess.GetLength(file), Stamp = File.GetLastWriteTimeUtc(file).Ticks,
            Body = total == buffer.Length ? buffer : buffer[..total],
        };
        if (request.Zip) Zip.Pack(answer);
        return answer;
    }

    /// <summary>Lit jusqu'à remplir <paramref name="buffer"/> ou atteindre la fin du fichier.</summary>
    internal static async Task<int> FillAsync(SafeFileHandle file, Memory<byte> buffer, long offset, CancellationToken ct)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            var n = await RandomAccess.ReadAsync(file, buffer[total..], offset + total, ct);
            if (n == 0) break;
            total += n;
        }
        return total;
    }

    /// <summary>Empreinte SHA-256 de chaque bloc : le demandeur sait ainsi lesquels il possède déjà.</summary>
    async Task<Msg> BlockHashesAsync(string fingerprint, Msg request, CancellationToken ct)
    {
        var (root, path, _, _) = Resolve(fingerprint, request.Path, Rights.Read);
        if (request.Offset < 0 || request.Count is < 0 or > Wire.HashBatch) throw new CloudDiskException(Err.Protocol);
        using var file = PathGuard.OpenFile(root, path);
        var block = GC.AllocateUninitializedArray<byte>(Wire.MaxBody);
        var hashes = new MemoryStream();
        for (var done = 0; done < request.Count; done += block.Length)
        {
            var n = await FillAsync(file, block, request.Offset + done, ct);
            if (n == 0) break;
            hashes.Write(SHA256.HashData(block.AsSpan(0, n)));
        }
        return new Msg { Size = RandomAccess.GetLength(file), Stamp = File.GetLastWriteTimeUtc(file).Ticks, Body = hashes.ToArray() };
    }

    /// <summary>Octets au hasard, sans toucher au disque, pour mesurer la liaison.</summary>
    Msg Speed(string fingerprint, Msg request)
    {
        Authorized(fingerprint);
        if (request.Count is < 0 or > Wire.MaxBody) throw new CloudDiskException(Err.Protocol);
        return new Msg { Body = Noise[..request.Count] };
    }

    async Task<Msg> HashAsync(string fingerprint, Msg request, CancellationToken ct)
    {
        var (root, path, _, _) = Resolve(fingerprint, request.Path, Rights.Read);
        using var file = PathGuard.OpenFile(root, path);
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[Wire.BlockSize];
        long offset = 0;
        int n;
        while ((n = await RandomAccess.ReadAsync(file, buffer, offset, ct)) > 0)
        {
            sha.AppendData(buffer, 0, n);
            offset += n;
        }
        return new Msg { Hash = sha.GetHashAndReset(), Size = offset };
    }

    Msg Search(string fingerprint, Msg request, CancellationToken ct)
    {
        var text = request.Name?.Trim();
        if (string.IsNullOrEmpty(text)) throw new CloudDiskException(Err.Protocol);
        var (root, path, rights, _) = Resolve(fingerprint, request.Path, Rights.Read);
        using var pinned = PathGuard.OpenFolder(root, path);
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.Hidden | FileAttributes.System,
        };
        var results = new FileSystemEnumerable<FileSystemInfo>(path, (ref FileSystemEntry e) => e.ToFileSystemInfo(), options)
        {
            ShouldIncludePredicate = (ref FileSystemEntry e) =>
            {
                ct.ThrowIfCancellationRequested();
                return e.FileName.Contains(text, StringComparison.CurrentCultureIgnoreCase);
            },
            // Les liens et jonctions peuvent mener hors du dossier partagé. Les fichiers OneDrive n'en sont pas.
            ShouldRecursePredicate = (ref FileSystemEntry e) =>
                !e.Attributes.HasFlag(FileAttributes.ReparsePoint) || e.ToFileSystemInfo().LinkTarget is null,
        };
        var prefix = "/" + string.Join('/', PathGuard.Split(request.Path));
        var found = results.Take(MaxSearchResults + 1)
            .Select(i => ToEntry(i, prefix + "/" + Path.GetRelativePath(path, i.FullName).Replace('\\', '/'))).ToList();
        return new Msg { Entries = found.Take(MaxSearchResults).ToList(), More = found.Count > MaxSearchResults, Rights = rights };
    }

    Msg MakeFolder(string fingerprint, Msg request)
    {
        var (root, path, _, _) = Resolve(fingerprint, request.Path, Rights.Write);
        if (!PathGuard.IsValidName(request.Name)) throw new CloudDiskException(Err.BadPath);
        using var pinned = PathGuard.OpenFolder(root, path);
        var target = Path.Combine(path, request.Name!);
        if (Path.Exists(target)) throw new CloudDiskException(Err.Exists);
        var folder = Directory.CreateDirectory(target);
        journal.Write("Dossier créé", Who(fingerprint), target);
        return new Msg { Entries = [ToEntry(folder)] };
    }

    /// <summary>Crée un fichier vide. N'écrase jamais un fichier existant.</summary>
    Msg CreateFile(string fingerprint, Msg request)
    {
        var (root, path, _, _) = Resolve(fingerprint, request.Path, Rights.Write);
        if (!PathGuard.IsValidName(request.Name)) throw new CloudDiskException(Err.BadPath);
        using var pinned = PathGuard.OpenFolder(root, path);
        var target = Path.Combine(path, request.Name!);
        File.OpenHandle(target, FileMode.CreateNew, FileAccess.Write).Dispose();
        _changed[fingerprint + target] = DateTime.UtcNow;
        journal.Write("Fichier créé", Who(fingerprint), target);
        return new Msg { Entries = [ToEntry(new FileInfo(target))] };
    }

    async Task<Msg> WriteAsync(string fingerprint, Msg request, CancellationToken ct)
    {
        using var file = OpenForWriting(fingerprint, request);
        await RandomAccess.WriteAsync(file, request.Body, request.Offset, ct);
        return Written(file);
    }

    Msg Change(string fingerprint, Msg request, Action<SafeFileHandle> change)
    {
        using var file = OpenForWriting(fingerprint, request);
        change(file);
        return Written(file);
    }

    static Msg Written(SafeFileHandle file) => new() { Size = RandomAccess.GetLength(file), Stamp = File.GetLastWriteTimeUtc(file).Ticks };

    SafeFileHandle OpenForWriting(string fingerprint, Msg request)
    {
        var (root, path, _, isRoot) = Resolve(fingerprint, request.Path, Rights.Write);
        if (isRoot) throw new CloudDiskException(Err.Denied);
        var file = PathGuard.OpenFile(root, path, FileAccess.ReadWrite);
        // Un fichier est écrit en milliers de morceaux : une seule ligne d'historique toutes les 10 minutes.
        var now = DateTime.UtcNow;
        if (_changed.Count > 10_000) _changed.Clear();
        if (!_changed.TryGetValue(fingerprint + path, out var last) || now - last > TimeSpan.FromMinutes(10))
        {
            _changed[fingerprint + path] = now;
            journal.Write("Fichier modifié", Who(fingerprint), path);
        }
        return file;
    }

    /// <summary>Renomme ou déplace dans le même dossier partagé. More : remplacer le fichier déjà présent.</summary>
    Msg Move(string fingerprint, Msg request)
    {
        var (root, path, _, isRoot) = Resolve(fingerprint, request.Path, Rights.Write);
        var (targetRoot, target, _, targetIsRoot) = Resolve(fingerprint, request.Target, Rights.Write);
        if (isRoot || targetIsRoot || root != targetRoot) throw new CloudDiskException(Err.Denied);
        using var pinned = PathGuard.OpenFolder(root, Path.GetDirectoryName(path)!);
        using var pinnedTarget = PathGuard.OpenFolder(root, Path.GetDirectoryName(target)!);
        var same = target.Equals(path, StringComparison.OrdinalIgnoreCase);
        if (!same && (Directory.Exists(target) || (File.Exists(target) && !request.More))) throw new CloudDiskException(Err.Exists);
        if (Directory.Exists(path)) Directory.Move(path, target);
        else File.Move(path, target, request.More);
        journal.Write("Déplacé", Who(fingerprint), path + " → " + target);
        return new Msg();
    }

    /// <summary>Dit d'avance si une suppression est possible : Windows ne sait plus signaler une erreur ensuite.</summary>
    Msg CheckDelete(string fingerprint, Msg request)
    {
        var (root, path, _, isRoot) = Resolve(fingerprint, request.Path, Rights.Delete);
        if (isRoot) throw new CloudDiskException(Err.Denied);
        PathGuard.EnsureDeletable(root, path);
        // Compte aussi les fichiers cachés, que l'autre PC ne voit pas.
        if (Directory.Exists(path) && Directory.EnumerateFileSystemEntries(path).Any()) throw new CloudDiskException(Err.NotEmpty);
        return new Msg();
    }

    Msg RemoveEmptyFolder(string fingerprint, Msg request)
    {
        CheckDelete(fingerprint, request);
        var (root, path, _, _) = Resolve(fingerprint, request.Path, Rights.Delete);
        using var pinned = PathGuard.OpenFolder(root, Path.GetDirectoryName(path)!);
        Directory.Delete(path);
        journal.Write("Supprimé", Who(fingerprint), path);
        return new Msg();
    }

    Msg Rename(string fingerprint, Msg request)
    {
        var (root, path, _, isRoot) = Resolve(fingerprint, request.Path, Rights.Write);
        if (isRoot) throw new CloudDiskException(Err.Denied);
        if (!PathGuard.IsValidName(request.Name)) throw new CloudDiskException(Err.BadPath);
        var parent = Path.GetDirectoryName(path)!;
        using var pinned = PathGuard.OpenFolder(root, parent);
        var target = Path.Combine(parent, request.Name!);
        if (Path.Exists(target) && !target.Equals(path, StringComparison.OrdinalIgnoreCase)) throw new CloudDiskException(Err.Exists);
        if (Directory.Exists(path)) Directory.Move(path, target);
        else File.Move(path, target);
        journal.Write("Renommé", Who(fingerprint), path + " → " + request.Name);
        return new Msg();
    }

    Msg Delete(string fingerprint, Msg request)
    {
        var (root, path, _, isRoot) = Resolve(fingerprint, request.Path, Rights.Delete);
        if (isRoot) throw new CloudDiskException(Err.Denied);
        using var pinned = PathGuard.OpenFolder(root, Path.GetDirectoryName(path)!);
        if (!Path.Exists(path)) throw new CloudDiskException(Err.NotFound);
        Recycle(path);
        journal.Write("Supprimé", Who(fingerprint), path);
        return new Msg();
    }

    string Who(string fingerprint) => config.Read(d => d.Devices.Find(x => x.Fingerprint == fingerprint)?.Name) ?? "";

    /// <summary>Envoie vers la corbeille, sans aucune fenêtre sur le PC hôte.</summary>
    static void Recycle(string path)
    {
        const uint delete = 3;
        const ushort silent = 0x4, noConfirmation = 0x10, allowUndo = 0x40, noErrorUi = 0x400, noMkdirUi = 0x200;
        var operation = new ShFileOp { Func = delete, From = path + "\0", Flags = silent | noConfirmation | allowUndo | noErrorUi | noMkdirUi };
        var result = SHFileOperationW(ref operation);
        if (result == 0 && !operation.Aborted) return;
        throw new CloudDiskException(result is 0x20 or 0x21 ? Err.Busy : result is 5 or 0x78 ? Err.Denied : Err.Io);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct ShFileOp
    {
        public nint Window;
        public uint Func;
        [MarshalAs(UnmanagedType.LPWStr)] public string From;
        [MarshalAs(UnmanagedType.LPWStr)] public string? To;
        public ushort Flags;
        [MarshalAs(UnmanagedType.Bool)] public bool Aborted;
        public nint NameMappings;
        [MarshalAs(UnmanagedType.LPWStr)] public string? ProgressTitle;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    static extern int SHFileOperationW(ref ShFileOp operation);
}
