using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;

namespace CloudDisk.Core;

/// <summary>Copie des fichiers distants sur ce PC, aussi vite que le réseau et les disques le permettent.</summary>
public static class Downloader
{
    const int BlocksInFlight = 16;
    /// <summary>Après une coupure de courant, la fin du fichier peut ne pas avoir atteint le disque : on la redemande.</summary>
    const long Rewind = 512L * 1024 * 1024;

    public sealed record Item(string RemotePath, string RelativeFolder, Entry Entry);

    /// <summary>Copie un fichier dans <paramref name="folder"/>. N'écrase jamais un fichier existant : « nom (2) » est utilisé si besoin.</summary>
    /// <remarks>
    /// La liaison chiffrée garantit déjà que rien n'est altéré en route : relire le fichier sur l'hôte doublerait le travail de son disque.
    /// Si la connexion se coupe, le début est gardé et la même copie reprend où elle en était.
    /// </remarks>
    /// <param name="progress">Reçoit (octets reçus, taille totale).</param>
    /// <returns>Chemin du fichier créé.</returns>
    public static async Task<string> FileAsync(RemotePc pc, string remotePath, string folder, Action<long, long> progress, CancellationToken ct, long rewind = Rewind)
    {
        var name = remotePath[(remotePath.LastIndexOf('/') + 1)..];
        if (!PathGuard.IsValidName(name)) throw new CloudDiskException(Err.BadPath);
        Directory.CreateDirectory(folder);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var blockSize = Wire.MaxBody;
        Task<Msg> Ask(long offset) => pc.RequestAsync(new Msg { Op = "read", Path = remotePath, Offset = offset, Count = blockSize }, stop.Token);

        Msg first;
        try { first = await Ask(0); }
        catch (CloudDiskException e) when (e.Code == Err.Protocol)
        {
            blockSize = Wire.BlockSize; // Hôte plus ancien que la version 0.1.5.
            first = await Ask(0);
        }
        long size = first.Size, stamp = first.Stamp;
        // Le nom dépend du contenu attendu : on ne reprend jamais le début d'une autre version du fichier.
        var partial = Path.Combine(folder, "." + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{pc.Host.Fingerprint}|{remotePath}|{size}|{stamp}")))[..32] + ".clouddisk");
        var blocks = new Queue<Task<Msg>>();
        try
        {
            var received = File.Exists(partial) ? Math.Max(0, new FileInfo(partial).Length - rewind) / blockSize * blockSize : 0;
            await using (var file = new FileStream(partial, new FileStreamOptions
            {
                Mode = received > 0 ? FileMode.Open : FileMode.Create, Access = FileAccess.Write, Share = FileShare.None, BufferSize = 0,
                Options = FileOptions.Asynchronous, PreallocationSize = received > 0 ? 0 : size, // Signale aussitôt un disque trop petit.
            }))
            {
                file.SetLength(received);
                file.Position = received;
                if (received == 0) blocks.Enqueue(Task.FromResult(first));
                var asked = received == 0 ? blockSize : received;
                var flushed = received;
                var flushing = Task.CompletedTask;
                while (received < size || blocks.Count > 0)
                {
                    while (blocks.Count < BlocksInFlight && asked < size)
                    {
                        blocks.Enqueue(Ask(asked));
                        asked += blockSize;
                    }
                    var block = await blocks.Dequeue();
                    // Le fichier a changé sur l'hôte pendant la copie : le résultat serait un mélange.
                    if (block.Stamp != stamp || block.Size != size || block.Body.Length != Math.Min(blockSize, size - received))
                        throw new CloudDiskException(Err.Changed);
                    await file.WriteAsync(block.Body, ct);
                    received += block.Body.Length;
                    progress(received, size);
                    if (received - flushed < rewind / 2) continue;
                    // Vide le cache vers le disque sans arrêter le réseau : au pire, il manque « rewind » octets.
                    await flushing;
                    flushed = received;
                    flushing = Task.Run(() => RandomAccess.FlushToDisk(file.SafeFileHandle), CancellationToken.None);
                }
                await flushing;
            }
            MarkAsDownloaded(partial);
            // À faire après la marque, dont l'écriture change la date.
            if (stamp > 0 && stamp < DateTime.MaxValue.Ticks) File.SetLastWriteTimeUtc(partial, new DateTime(stamp, DateTimeKind.Utc));
            return MoveToFreeName(partial, folder, name);
        }
        catch (Exception e)
        {
            stop.Cancel();
            await ((Task)Task.WhenAll(blocks)).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (e is not CloudDiskException { Code: Err.Offline }) File.Delete(partial);
            throw;
        }
    }

    /// <summary>
    /// Copie un dossier entier. Les fichiers déjà copiés, de même taille et de même date, sont gardés :
    /// relancer une copie interrompue ne transfère que ce qui manque.
    /// </summary>
    /// <param name="progress">Reçoit (octets reçus, taille totale).</param>
    /// <returns>Nombre de fichiers présents à la fin, et chemins de ceux qui n'ont pas pu être copiés.</returns>
    public static async Task<(int Copied, List<string> Failed)> FolderAsync(RemotePc pc, string remoteFolder, string folder, Action<long, long> progress, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.Combine(folder, remoteFolder[(remoteFolder.LastIndexOf('/') + 1)..]));
        var missing = new List<Item>();
        var failed = new List<string>();
        long total = 0, done = 0;
        var copied = 0;
        await foreach (var item in ItemsInAsync(pc, remoteFolder, ct))
        {
            var target = Path.Combine(folder, item.RelativeFolder, item.Entry.Name);
            if (item.Entry.IsFolder) { Directory.CreateDirectory(target); continue; }
            total += item.Entry.Size;
            if (!IsSame(target, item.Entry)) { missing.Add(item); continue; }
            done += item.Entry.Size;
            copied++;
        }
        progress(done, total);
        if (new DriveInfo(Path.GetPathRoot(Path.GetFullPath(folder))!) is var disk && disk.AvailableFreeSpace < total - done)
            throw new IOException("Disque plein", unchecked((int)0x80070070));

        async ValueTask CopyAsync(Item item, CancellationToken token)
        {
            long last = 0;
            try
            {
                await FileAsync(pc, item.RemotePath, Path.Combine(folder, item.RelativeFolder), (received, _) =>
                {
                    var now = Interlocked.Add(ref done, received - last);
                    last = received;
                    progress(Math.Min(now, total), total);
                }, token);
                Interlocked.Increment(ref copied);
            }
            // Un fichier ouvert ou protégé sur l'hôte n'empêche pas de copier les autres.
            catch (CloudDiskException e) when (e.Code is not (Err.Offline or Err.NotAuthorized))
            {
                Interlocked.Add(ref done, item.Entry.Size - last);
                lock (failed) failed.Add(item.RemotePath);
            }
        }

        // Petits fichiers : surtout de l'attente de réponses, donc beaucoup ensemble. Gros fichiers : un par un, pour ne pas
        // faire sauter la tête d'un disque dur d'un fichier à l'autre.
        long from = -1;
        foreach (var (upTo, together) in new[] { ((long)Wire.MaxBody, 32), (32L * Wire.MaxBody, 4), (long.MaxValue, 1) })
        {
            await Parallel.ForEachAsync(missing.Where(i => i.Entry.Size > from && i.Entry.Size <= upTo), new ParallelOptions { MaxDegreeOfParallelism = together, CancellationToken = ct }, CopyAsync);
            from = upTo;
        }
        return (copied, failed);
    }

    /// <summary>Même taille et même date, à 2 secondes près : c'est la précision des clés USB en FAT32.</summary>
    static bool IsSame(string path, Entry entry)
    {
        var local = new FileInfo(path);
        return local.Exists && local.Length == entry.Size && (local.LastWriteTimeUtc - entry.Modified).Duration() <= TimeSpan.FromSeconds(2);
    }

    static string MoveToFreeName(string partial, string folder, string name)
    {
        for (var n = 1; ; n++)
        {
            var target = Path.Combine(folder, n == 1 ? name : $"{Path.GetFileNameWithoutExtension(name)} ({n}){Path.GetExtension(name)}");
            if (Path.Exists(target)) continue;
            try { File.Move(partial, target); return target; }
            catch (IOException) when (Path.Exists(target)) { /* Créé entre-temps par un autre transfert. */ }
        }
    }

    /// <summary>Marque « provenant d'Internet », pour que Windows et Office contrôlent le fichier à l'ouverture.</summary>
    static void MarkAsDownloaded(string file)
    {
        try { File.WriteAllText(file + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n"); }
        catch (Exception e) when (e is IOException or NotSupportedException or ArgumentException) { /* Disque sans flux NTFS (clé USB en FAT32). */ }
    }

    /// <summary>Contenu d'un dossier distant, sous-dossiers compris, avec le dossier local relatif de chaque élément.</summary>
    public static async IAsyncEnumerable<Item> ItemsInAsync(RemotePc pc, string remoteFolder, [EnumeratorCancellation] CancellationToken ct)
    {
        const int maxDepth = 100; // Protège d'une arborescence infinie envoyée par un hôte malveillant.
        var folders = new Stack<(string Remote, string Relative, int Depth)>();
        folders.Push((remoteFolder, remoteFolder[(remoteFolder.LastIndexOf('/') + 1)..], 0));
        while (folders.TryPop(out var folder))
        {
            long offset = 0;
            for (var more = true; more;)
            {
                (var entries, var received, more, _) = await pc.ListAsync(folder.Remote, offset, ct);
                offset += received;
                foreach (var e in entries)
                {
                    var remote = folder.Remote + "/" + e.Name;
                    if (e.IsFolder && folder.Depth >= maxDepth) continue;
                    yield return new Item(remote, folder.Relative, e);
                    if (e.IsFolder) folders.Push((remote, Path.Combine(folder.Relative, e.Name), folder.Depth + 1));
                }
            }
        }
    }
}
