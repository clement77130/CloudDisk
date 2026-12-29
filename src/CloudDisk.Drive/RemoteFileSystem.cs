using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using CloudDisk.Core;
using Fsp;
using FileInfo = Fsp.Interop.FileInfo;
using VolumeInfo = Fsp.Interop.VolumeInfo;

namespace CloudDisk.Drive;

/// <summary>
/// Traduit les opérations de Windows en demandes au PC distant. WinFsp intercepte les exceptions
/// de chaque opération et les passe à <see cref="ExceptionHandler"/>.
/// </summary>
sealed class RemoteFileSystem(RemotePc pc, bool allowPrograms) : FileSystemBase
{
    /// <summary>Au-delà, l'opération échoue plutôt que de figer l'Explorateur.</summary>
    static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(15);
    /// <summary>Évite de redemander un dossier que l'Explorateur interroge plusieurs fois de suite.</summary>
    static readonly TimeSpan ListingLife = TimeSpan.FromSeconds(3);

    // Windows applique ces droits, et l'hôte les revérifie. Par défaut, les fichiers ne sont pas exécutables :
    // un programme lancé depuis ce lecteur échappe à l'avertissement « provenant d'Internet ».
    const int ReadOnly = 0x120089, Execute = 0x20, Modify = 0x116, DeleteOrRename = 0x10000;
    static readonly ConcurrentDictionary<int, byte[]> Descriptors = new();

    readonly ConcurrentDictionary<string, (Task<List<Entry>> Entries, DateTime Expires)> _listings = new(StringComparer.OrdinalIgnoreCase);
    readonly ConcurrentDictionary<string, (Rights Rights, DateTime Expires)> _rights = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, Node> _open = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Un fichier ou un dossier ouvert, commun à tous les programmes qui l'utilisent.</summary>
    sealed class Node(string path, Entry entry)
    {
        public string Path = path;
        public Entry Entry = entry;
        public int Handles;
        BlockReader? _reader;

        public BlockReader Reader(RemotePc pc) { lock (this) return _reader ??= new BlockReader(pc, Path, Entry.Size); }

        /// <summary>Oublie les données lues d'avance, devenues fausses.</summary>
        public void ResetReader()
        {
            lock (this)
            {
                _reader?.Dispose();
                _reader = null;
            }
        }
    }

    /// <summary>Une ouverture d'un dossier, avec sa propre lecture du contenu.</summary>
    sealed class Handle
    {
        public List<Entry>? Listing;
    }

    static T Wait<T>(Task<T> task) => task.WaitAsync(MaxWait).GetAwaiter().GetResult();

    Msg Ask(Msg request) => Wait(pc.RequestAsync(request));

    /// <summary>Demande une modification, puis oublie les listes de dossiers, devenues fausses.</summary>
    Msg Change(Msg request)
    {
        try { return Ask(request); }
        finally { _listings.Clear(); }
    }

    public override int ExceptionHandler(Exception e) => (e as CloudDiskException)?.Code switch
    {
        Err.NotFound => STATUS_OBJECT_NAME_NOT_FOUND,
        Err.Denied or Err.NotAuthorized => STATUS_ACCESS_DENIED,
        Err.BadPath => STATUS_OBJECT_NAME_INVALID,
        Err.Busy => STATUS_SHARING_VIOLATION,
        Err.Exists => STATUS_OBJECT_NAME_COLLISION,
        Err.NotEmpty => STATUS_DIRECTORY_NOT_EMPTY,
        Err.Full => STATUS_DISK_FULL,
        Err.Offline => STATUS_CONNECTION_DISCONNECTED,
        _ when e is TimeoutException => STATUS_IO_TIMEOUT,
        _ => STATUS_UNEXPECTED_IO_ERROR,
    };

    // ---- Droits ----

    static string ShareOf(string path) => "/" + PathGuard.Split(path)[0];

    Rights RightsOn(string path)
    {
        var share = ShareOf(path);
        if (_rights.TryGetValue(share, out var known) && known.Expires > DateTime.UtcNow) return known.Rights;
        var rights = Ask(new Msg { Op = "stat", Path = share }).Rights;
        _rights[share] = (rights, DateTime.UtcNow + ListingLife);
        return rights;
    }

    byte[] Security(string path, bool isFolder)
    {
        var depth = PathGuard.Split(path).Length;
        var rights = depth == 0 ? Rights.Read : RightsOn(path);
        var mask = ReadOnly;
        if (isFolder || allowPrograms) mask |= Execute;
        if (rights.HasFlag(Rights.Write)) mask |= Modify;
        // Windows demande le même droit pour renommer et pour supprimer : l'hôte fait la différence.
        // Le dossier partagé lui-même ne peut être ni renommé ni supprimé.
        if (depth > 1 && (rights & (Rights.Write | Rights.Delete)) != 0) mask |= DeleteOrRename;
        return Descriptors.GetOrAdd(mask, m =>
        {
            var descriptor = new RawSecurityDescriptor($"O:SYG:SYD:P(A;;FA;;;SY)(A;;0x{m:x};;;{WindowsIdentity.GetCurrent().User!.Value})");
            var bytes = new byte[descriptor.BinaryLength];
            descriptor.GetBinaryForm(bytes, 0);
            return bytes;
        });
    }

    // ---- Recherche d'éléments ----

    static string ToRemote(string windowsPath) => windowsPath.Replace('\\', '/');

    static (string Parent, string Name) Cut(string path)
    {
        var slash = path.LastIndexOf('/');
        return (slash <= 0 ? "/" : path[..slash], path[(slash + 1)..]);
    }

    Entry Find(string path)
    {
        if (path == "/") return new Entry("", true, 0, DateTime.UtcNow);
        var (parent, name) = Cut(path);
        if (_listings.TryGetValue(parent, out var known) && known.Expires > DateTime.UtcNow && known.Entries.IsCompletedSuccessfully)
            return known.Entries.Result.Find(e => e.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) ?? throw new CloudDiskException(Err.NotFound);
        return Single(Ask(new Msg { Op = "stat", Path = path }));
    }

    static Entry Single(Msg answer) => answer.Entries is [var entry] ? entry : throw new CloudDiskException(Err.Protocol);

    List<Entry> List(string path)
    {
        var now = DateTime.UtcNow;
        foreach (var old in _listings) if (old.Value.Expires < now) _listings.TryRemove(old);
        var listing = _listings.GetOrAdd(path, p => (ListAllAsync(p), now + ListingLife));
        try { return Wait(listing.Entries); }
        catch { _listings.TryRemove(new(path, listing)); throw; }
    }

    async Task<List<Entry>> ListAllAsync(string path)
    {
        var all = new List<Entry>();
        long offset = 0;
        for (var more = true; more;)
        {
            (var entries, var received, more, _) = await pc.ListAsync(path, offset).ConfigureAwait(false);
            offset += received;
            all.AddRange(entries);
        }
        return all;
    }

    static FileInfo Info(Entry entry)
    {
        var time = entry.Modified.Year > 1601 ? (ulong)entry.Modified.ToFileTimeUtc() : 0;
        var size = (ulong)Math.Max(0, entry.Size);
        return new FileInfo
        {
            FileAttributes = (uint)(entry.IsFolder ? FileAttributes.Directory : FileAttributes.Archive),
            FileSize = size, AllocationSize = (size + 4095) / 4096 * 4096,
            CreationTime = time, LastAccessTime = time, LastWriteTime = time, ChangeTime = time,
        };
    }

    /// <summary>Le fichier ouvert à ce chemin, partagé s'il l'est déjà : sa taille doit être la même pour tous.</summary>
    Node Attach(string path, Entry entry)
    {
        lock (_open)
        {
            if (!_open.TryGetValue(path, out var node)) _open[path] = node = new Node(path, entry);
            else if (node.Entry != entry)
            {
                node.Entry = entry;
                node.ResetReader();
            }
            node.Handles++;
            return node;
        }
    }

    // ---- Lecture ----

    public override int GetVolumeInfo(out VolumeInfo info)
    {
        info = default;
        var disk = Ask(new Msg { Op = "stat", Path = "/" });
        info.TotalSize = (ulong)Math.Max(0, disk.Size);
        info.FreeSize = (ulong)Math.Max(0, disk.Offset);
        var label = "CloudDisk - " + pc.Host.Name;
        info.SetVolumeLabel(label[..Math.Min(32, label.Length)]);
        return STATUS_SUCCESS;
    }

    public override int GetSecurityByName(string fileName, out uint attributes, ref byte[] security)
    {
        var path = ToRemote(fileName);
        var entry = Find(path);
        attributes = Info(entry).FileAttributes;
        if (security is not null) security = Security(path, entry.IsFolder);
        return STATUS_SUCCESS;
    }

    public override int GetSecurity(object node, object desc, ref byte[] security)
    {
        var n = (Node)node;
        security = Security(n.Path, n.Entry.IsFolder);
        return STATUS_SUCCESS;
    }

    public override int Open(string fileName, uint createOptions, uint grantedAccess, out object node, out object desc, out FileInfo info, out string? normalizedName)
    {
        var path = ToRemote(fileName);
        var n = Attach(path, Find(path));
        // Sans ce nom, WinFsp compare en majuscules et ignore un renommage qui ne change que la casse.
        (node, desc, info, normalizedName) = (n, new Handle(), Info(n.Entry), fileName);
        return STATUS_SUCCESS;
    }

    public override void Close(object node, object desc)
    {
        var n = (Node)node;
        lock (_open)
        {
            if (--n.Handles > 0) return;
            if (_open.TryGetValue(n.Path, out var current) && current == n) _open.Remove(n.Path);
        }
        n.ResetReader();
    }

    public override int GetFileInfo(object node, object desc, out FileInfo info)
    {
        info = Info(((Node)node).Entry);
        return STATUS_SUCCESS;
    }

    public override int Read(object node, object desc, IntPtr buffer, ulong offset, uint length, out uint transferred)
    {
        var n = (Node)node;
        transferred = 0;
        if (offset >= (ulong)n.Entry.Size) return STATUS_END_OF_FILE;
        transferred = (uint)n.Reader(pc).Read(buffer, (long)offset, (int)length, MaxWait);
        return transferred == 0 ? STATUS_END_OF_FILE : STATUS_SUCCESS;
    }

    public override bool ReadDirectoryEntry(object node, object desc, string pattern, string marker, ref object? context, out string? fileName, out FileInfo info)
    {
        var n = (Node)node;
        var h = (Handle)desc;
        if (context is null)
        {
            // Sans repère, c'est une nouvelle lecture du dossier. Avec, on reprend après l'élément indiqué, dans la même liste.
            if (marker is null || h.Listing is null)
            {
                h.Listing = List(n.Path);
                if (n.Path != "/") h.Listing = [n.Entry with { Name = "." }, n.Entry with { Name = ".." }, .. h.Listing];
            }
            context = marker is null ? 0 : h.Listing.FindIndex(e => e.Name == marker) + 1;
        }
        var index = (int)context;
        if (index >= h.Listing!.Count)
        {
            fileName = null;
            info = default;
            return false;
        }
        context = index + 1;
        fileName = h.Listing[index].Name;
        info = Info(h.Listing[index]);
        return true;
    }

    // ---- Écriture : Windows n'annonce le succès au programme qu'après la réponse de l'hôte ----

    public override int Create(string fileName, uint createOptions, uint grantedAccess, uint attributes, byte[] security, ulong allocationSize,
        out object node, out object desc, out FileInfo info, out string? normalizedName)
    {
        var path = ToRemote(fileName);
        var (parent, name) = Cut(path);
        var op = (createOptions & FILE_DIRECTORY_FILE) != 0 ? "mkdir" : "create";
        var n = Attach(path, Single(Change(new Msg { Op = op, Path = parent, Name = name })));
        // Sans ce nom, WinFsp compare en majuscules et ignore un renommage qui ne change que la casse.
        (node, desc, info, normalizedName) = (n, new Handle(), Info(n.Entry), fileName);
        return STATUS_SUCCESS;
    }

    public override int Overwrite(object node, object desc, uint attributes, bool replaceAttributes, ulong allocationSize, out FileInfo info)
    {
        Resize((Node)node, 0, out info);
        return STATUS_SUCCESS;
    }

    public override int SetFileSize(object node, object desc, ulong newSize, bool setAllocationSize, out FileInfo info)
    {
        var n = (Node)node;
        // Une place réservée plus grande que le fichier ne change pas sa taille.
        if (setAllocationSize && newSize >= (ulong)n.Entry.Size) info = Info(n.Entry);
        else Resize(n, checked((long)newSize), out info);
        return STATUS_SUCCESS;
    }

    void Resize(Node n, long size, out FileInfo info)
    {
        Modified(n, Change(new Msg { Op = "resize", Path = n.Path, Size = size }));
        info = Info(n.Entry);
    }

    static void Modified(Node n, params ReadOnlySpan<Msg> answers)
    {
        foreach (var a in answers)
            n.Entry = n.Entry with { Size = a.Size, Modified = new DateTime(a.Stamp, DateTimeKind.Utc) };
        n.ResetReader();
    }

    public override int Write(object node, object desc, IntPtr buffer, ulong offset, uint length, bool writeToEndOfFile, bool constrainedIo, out uint transferred, out FileInfo info)
    {
        var n = (Node)node;
        lock (n)
        {
            var size = n.Entry.Size;
            var start = writeToEndOfFile ? size : checked((long)offset);
            // Écriture venant du cache de Windows : elle ne doit jamais agrandir le fichier.
            var count = constrainedIo ? (int)Math.Clamp(size - start, 0, length) : (int)length;
            if (count > 0)
            {
                var parts = new List<Task<Msg>>();
                for (var done = 0; done < count; done += Wire.BlockSize)
                {
                    var body = new byte[Math.Min(Wire.BlockSize, count - done)];
                    Marshal.Copy(buffer + done, body, 0, body.Length);
                    parts.Add(pc.RequestAsync(new Msg { Op = "write", Path = n.Path, Offset = start + done, Body = body }));
                }
                try
                {
                    var answers = Wait(Task.WhenAll(parts));
                    // Les morceaux partent ensemble : la taille finale est la plus grande annoncée.
                    Modified(n, answers.MaxBy(a => a.Size)!);
                }
                catch
                {
                    n.ResetReader();
                    throw;
                }
                finally { _listings.Clear(); }
            }
            transferred = (uint)count;
            info = Info(n.Entry);
        }
        return STATUS_SUCCESS;
    }

    public override int Flush(object? node, object? desc, out FileInfo info)
    {
        info = default;
        if (node is not Node n) return STATUS_SUCCESS; // Tout le lecteur : rien n'est jamais en attente ici.
        if (!n.Entry.IsFolder) Ask(new Msg { Op = "flush", Path = n.Path });
        info = Info(n.Entry);
        return STATUS_SUCCESS;
    }

    /// <summary>Seule la date de modification est conservée ; les attributs (caché, lecture seule) sont ignorés.</summary>
    public override int SetBasicInfo(object node, object desc, uint attributes, ulong creation, ulong lastAccess, ulong lastWrite, ulong change, out FileInfo info)
    {
        var n = (Node)node;
        if (lastWrite != 0 && !n.Entry.IsFolder)
            Modified(n, Change(new Msg { Op = "touch", Path = n.Path, Stamp = DateTime.FromFileTimeUtc(checked((long)lastWrite)).Ticks }));
        info = Info(n.Entry);
        return STATUS_SUCCESS;
    }

    public override int CanDelete(object node, object desc, string fileName)
    {
        Ask(new Msg { Op = "candelete", Path = ((Node)node).Path });
        return STATUS_SUCCESS;
    }

    public override void Cleanup(object node, object desc, string? fileName, uint flags)
    {
        var n = (Node)node;
        if ((flags & CleanupDelete) == 0) return;
        n.ResetReader(); // Une lecture d'avance encore en cours garderait le fichier ouvert sur l'hôte.
        Change(new Msg { Op = n.Entry.IsFolder ? "rmdir" : "delete", Path = n.Path });
        lock (_open) if (_open.TryGetValue(n.Path, out var current) && current == n) _open.Remove(n.Path);
    }

    public override int Rename(object node, object desc, string fileName, string newFileName, bool replaceIfExists)
    {
        string from = ToRemote(fileName), to = ToRemote(newFileName);
        // D'un dossier partagé à un autre, Windows copie puis supprime, avec les droits de chacun.
        if (PathGuard.Split(to).Length < 2 || !ShareOf(from).Equals(ShareOf(to), StringComparison.OrdinalIgnoreCase)) return STATUS_NOT_SAME_DEVICE;
        ((Node)node).ResetReader();
        Change(new Msg { Op = "move", Path = from, Target = to, More = replaceIfExists });
        lock (_open)
            foreach (var n in _open.Values.Where(n => n.Path.Equals(from, StringComparison.OrdinalIgnoreCase) || n.Path.StartsWith(from + "/", StringComparison.OrdinalIgnoreCase)).ToList())
            {
                _open.Remove(n.Path);
                n.Path = to + n.Path[from.Length..];
                n.ResetReader();
                _open[n.Path] = n;
            }
        return STATUS_SUCCESS;
    }

    /// <summary>Lecture par blocs, en demandant les suivants d'avance quand le fichier est lu dans l'ordre.</summary>
    sealed class BlockReader(RemotePc pc, string path, long size) : IDisposable
    {
        const int ReadAhead = 24, MaxBlocks = 256; // 16 Mo au plus par fichier ouvert.
        readonly Dictionary<long, Task<Msg>> _blocks = [];
        readonly Queue<long> _oldest = new();
        readonly CancellationTokenSource _closed = new();
        long _expected, _stamp;

        public int Read(IntPtr buffer, long offset, int length, TimeSpan maxWait)
        {
            length = (int)Math.Min(length, size - offset);
            if (length <= 0) return 0;
            long first = offset / Wire.BlockSize, last = (offset + length - 1) / Wire.BlockSize, end = (size - 1) / Wire.BlockSize;
            var needed = new List<Task<Msg>>();
            lock (_blocks)
            {
                var sequential = Math.Abs(first - _expected) <= 1 || _blocks.ContainsKey(first);
                _expected = last + 1;
                for (var i = first; i <= last; i++) needed.Add(Ask(i));
                if (sequential) for (var i = last + 1; i <= Math.Min(end, last + ReadAhead); i++) Ask(i);
                // Un jeu lit souvent plusieurs endroits d'un fichier en alternance : on garde les blocs les plus récents.
                while (_oldest.Count > MaxBlocks) _blocks.Remove(_oldest.Dequeue());
            }

            var done = 0;
            for (var i = 0; i < needed.Count; i++)
            {
                var skip = i == 0 ? (int)(offset % Wire.BlockSize) : 0;
                Msg block;
                try { block = needed[i].WaitAsync(maxWait).GetAwaiter().GetResult(); }
                catch
                {
                    lock (_blocks) _blocks.Remove(first + i); // Une nouvelle lecture doit pouvoir réessayer.
                    throw;
                }
                // Le fichier a changé sur l'hôte : une erreur vaut mieux qu'un mélange de deux versions.
                var stamp = Interlocked.CompareExchange(ref _stamp, block.Stamp, 0);
                if ((stamp != 0 && stamp != block.Stamp) || block.Size != size) throw new CloudDiskException(Err.Changed);
                var count = Math.Min(block.Body.Length - skip, length - done);
                if (count <= 0) break;
                Marshal.Copy(block.Body, skip, buffer + done, count);
                done += count;
            }
            return done;
        }

        Task<Msg> Ask(long index)
        {
            if (_blocks.TryGetValue(index, out var block)) return block;
            block = pc.RequestAsync(new Msg { Op = "read", Path = path, Offset = index * Wire.BlockSize, Count = Wire.BlockSize }, _closed.Token);
            _ = block.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted); // Un bloc demandé d'avance peut n'être jamais lu.
            _oldest.Enqueue(index);
            return _blocks[index] = block;
        }

        public void Dispose() => _closed.Cancel();
    }
}
