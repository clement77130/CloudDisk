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

    // Windows applique lui-même la lecture seule. Par défaut, les fichiers ne sont pas exécutables : un programme
    // lancé depuis ce lecteur échappe à l'avertissement « provenant d'Internet ».
    const int ReadOnly = 0x120089, ReadAndExecute = 0x1200A9;
    static readonly byte[] FolderSecurity = Security(ReadAndExecute);
    readonly byte[] FileSecurity = Security(allowPrograms ? ReadAndExecute : ReadOnly);

    readonly ConcurrentDictionary<string, (Task<List<Entry>> Entries, DateTime Expires)> _listings = new(StringComparer.OrdinalIgnoreCase);

    sealed class Node(string path, Entry entry)
    {
        public string Path => path;
        public Entry Entry => entry;
        public BlockReader? Reader;
        public List<Entry>? Listing;
    }

    static byte[] Security(int rights)
    {
        var user = WindowsIdentity.GetCurrent().User!.Value;
        var descriptor = new RawSecurityDescriptor($"O:SYG:SYD:P(A;;FA;;;SY)(A;;0x{rights:x};;;{user})");
        var bytes = new byte[descriptor.BinaryLength];
        descriptor.GetBinaryForm(bytes, 0);
        return bytes;
    }

    static T Wait<T>(Task<T> task) => task.WaitAsync(MaxWait).GetAwaiter().GetResult();

    public override int ExceptionHandler(Exception e) => (e as CloudDiskException)?.Code switch
    {
        Err.NotFound => STATUS_OBJECT_NAME_NOT_FOUND,
        Err.Denied or Err.NotAuthorized => STATUS_ACCESS_DENIED,
        Err.BadPath => STATUS_OBJECT_NAME_INVALID,
        Err.Busy => STATUS_SHARING_VIOLATION,
        Err.Offline => STATUS_CONNECTION_DISCONNECTED,
        _ when e is TimeoutException => STATUS_IO_TIMEOUT,
        _ => STATUS_UNEXPECTED_IO_ERROR,
    };

    // ---- Recherche d'éléments ----

    static string ToRemote(string windowsPath) => windowsPath.Replace('\\', '/');

    Entry Find(string path)
    {
        if (path == "/") return new Entry("", true, 0, DateTime.UtcNow);
        var slash = path.LastIndexOf('/');
        var parent = slash == 0 ? "/" : path[..slash];
        var name = path[(slash + 1)..];
        if (_listings.TryGetValue(parent, out var known) && known.Expires > DateTime.UtcNow && known.Entries.IsCompletedSuccessfully)
            return known.Entries.Result.Find(e => e.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) ?? throw new CloudDiskException(Err.NotFound);
        var answer = Wait(pc.RequestAsync(new Msg { Op = "stat", Path = path }));
        return answer.Entries is [var entry] ? entry : throw new CloudDiskException(Err.Protocol);
    }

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

    // ---- Opérations de Windows ----

    public override int GetVolumeInfo(out VolumeInfo info)
    {
        info = default;
        var disk = Wait(pc.RequestAsync(new Msg { Op = "stat", Path = "/" }));
        info.TotalSize = (ulong)Math.Max(0, disk.Size);
        info.FreeSize = (ulong)Math.Max(0, disk.Offset);
        var label = "CloudDisk - " + pc.Host.Name;
        info.SetVolumeLabel(label[..Math.Min(32, label.Length)]);
        return STATUS_SUCCESS;
    }

    public override int GetSecurityByName(string fileName, out uint attributes, ref byte[] security)
    {
        var entry = Find(ToRemote(fileName));
        attributes = Info(entry).FileAttributes;
        if (security is not null) security = entry.IsFolder ? FolderSecurity : FileSecurity;
        return STATUS_SUCCESS;
    }

    public override int GetSecurity(object node, object desc, ref byte[] security)
    {
        security = ((Node)node).Entry.IsFolder ? FolderSecurity : FileSecurity;
        return STATUS_SUCCESS;
    }

    public override int Open(string fileName, uint createOptions, uint grantedAccess, out object node, out object? desc, out FileInfo info, out string? normalizedName)
    {
        var path = ToRemote(fileName);
        var entry = Find(path);
        node = new Node(path, entry);
        desc = null;
        normalizedName = null;
        info = Info(entry);
        return STATUS_SUCCESS;
    }

    public override void Close(object node, object desc) => ((Node)node).Reader?.Dispose();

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
        lock (n) n.Reader ??= new BlockReader(pc, n.Path, n.Entry.Size);
        transferred = (uint)n.Reader.Read(buffer, (long)offset, (int)length, MaxWait);
        return transferred == 0 ? STATUS_END_OF_FILE : STATUS_SUCCESS;
    }

    public override bool ReadDirectoryEntry(object node, object desc, string pattern, string marker, ref object? context, out string? fileName, out FileInfo info)
    {
        var n = (Node)node;
        if (context is null)
        {
            // Sans repère, c'est une nouvelle lecture du dossier. Avec, on reprend après l'élément indiqué, dans la même liste.
            if (marker is null || n.Listing is null)
            {
                n.Listing = List(n.Path);
                if (n.Path != "/") n.Listing = [n.Entry with { Name = "." }, n.Entry with { Name = ".." }, .. n.Listing];
            }
            context = marker is null ? 0 : n.Listing.FindIndex(e => e.Name == marker) + 1;
        }
        var index = (int)context;
        if (index >= n.Listing!.Count)
        {
            fileName = null;
            info = default;
            return false;
        }
        context = index + 1;
        fileName = n.Listing[index].Name;
        info = Info(n.Listing[index]);
        return true;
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
            long first = offset / Wire.BlockSize, last = (offset + length - 1) / Wire.BlockSize, end = (size - 1) / Wire.BlockSize;
            var needed = new List<Task<Msg>>();
            lock (_blocks)
            {
                var sequential = Math.Abs(first - _expected) <= 1 || _blocks.ContainsKey(first);
                _expected = last + 1;
                for (var i = first; i <= last; i++) needed.Add(Ask(i));
                if (sequential) for (var i = last + 1; i <= Math.Min(end, last + ReadAhead); i++) Ask(i);
                // Un jeu lit souvent plusieurs endroits d'un fichier en alternance : on garde les blocs les plus récents.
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
