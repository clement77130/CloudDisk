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

    /// <summary>Date d'un fichier en cours de modification : plus ancienne que tout, pour que la prochaine mise à jour le répare.</summary>
    static readonly DateTime Unfinished = new(1980, 1, 2, 0, 0, 0, DateTimeKind.Utc);

    public sealed record Item(string RemotePath, string RelativeFolder, Entry Entry);

    /// <summary>Copie un fichier dans <paramref name="folder"/>. N'écrase un fichier existant que si <paramref name="replace"/> le demande : sinon, « nom (2) » est utilisé.</summary>
    /// <remarks>
    /// La liaison chiffrée garantit déjà que rien n'est altéré en route : relire le fichier sur l'hôte doublerait le travail de son disque.
    /// Si la connexion se coupe, le début est gardé et la même copie reprend où elle en était.
    /// </remarks>
    /// <param name="progress">Reçoit (octets reçus, taille totale).</param>
    /// <returns>Chemin du fichier créé.</returns>
    public static async Task<string> FileAsync(RemotePc pc, string remotePath, string folder, Action<long, long> progress, CancellationToken ct, long rewind = Rewind, bool replace = false)
    {
        var name = remotePath[(remotePath.LastIndexOf('/') + 1)..];
        if (!PathGuard.IsValidName(name)) throw new CloudDiskException(Err.BadPath);
        Directory.CreateDirectory(folder);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var blockSize = Wire.MaxBody;
        Task<Msg> Ask(long offset) => pc.RequestAsync(new Msg { Op = "read", Path = remotePath, Offset = offset, Count = blockSize, Zip = pc.Compress }, stop.Token);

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
            if (!replace) return MoveToFreeName(partial, folder, name);
            File.Move(partial, Path.Combine(folder, name), overwrite: true);
            return Path.Combine(folder, name);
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
    /// <param name="update">Remplace les fichiers plus anciens ici que sur l'hôte, en ne transférant que leurs blocs différents. Rien n'est supprimé.</param>
    /// <returns>Nombre de fichiers à jour à la fin, chemins de ceux qui n'ont pas pu être copiés, et nombre de fichiers gardés car plus récents ici.</returns>
    public static async Task<(int Copied, List<string> Failed, int Kept)> FolderAsync(RemotePc pc, string remoteFolder, string folder, Action<long, long> progress, CancellationToken ct, bool update = false)
    {
        Directory.CreateDirectory(Path.Combine(folder, remoteFolder[(remoteFolder.LastIndexOf('/') + 1)..]));
        var missing = new List<Item>();
        var failed = new List<string>();
        long total = 0, done = 0, needed = 0;
        int copied = 0, kept = 0;
        await foreach (var item in ItemsInAsync(pc, remoteFolder, ct))
        {
            var target = Path.Combine(folder, item.RelativeFolder, item.Entry.Name);
            if (item.Entry.IsFolder) { Directory.CreateDirectory(target); continue; }
            total += item.Entry.Size;
            var isSame = IsSame(target, item.Entry);
            // Plus récent ici : une sauvegarde ou des réglages modifiés sur ce PC.
            var isNewer = update && !isSame && File.Exists(target) && File.GetLastWriteTimeUtc(target) > item.Entry.Modified;
            if (!isSame && !isNewer)
            {
                missing.Add(item);
                if (!update || !File.Exists(target)) needed += item.Entry.Size;
                continue;
            }
            done += item.Entry.Size;
            if (isNewer) kept++; else copied++;
        }
        progress(done, total);
        if (new DriveInfo(Path.GetPathRoot(Path.GetFullPath(folder))!) is var disk && disk.AvailableFreeSpace < needed)
            throw new IOException("Disque plein", unchecked((int)0x80070070));

        async ValueTask CopyAsync(Item item, CancellationToken token)
        {
            long last = 0;
            void Report(long received, long _)
            {
                var now = Interlocked.Add(ref done, received - last);
                last = received;
                progress(Math.Min(now, total), total);
            }
            var into = Path.Combine(folder, item.RelativeFolder);
            var target = Path.Combine(into, item.Entry.Name);
            try
            {
                if (!update || item.Entry.Size <= Wire.MaxBody || !File.Exists(target) || !await PatchAsync(pc, item, target, Report, token))
                    await FileAsync(pc, item.RemotePath, into, Report, token, replace: update);
                Interlocked.Increment(ref copied);
            }
            // Un fichier ouvert ou protégé, sur l'hôte ou ici, n'empêche pas de copier les autres.
            catch (Exception e) when (e is CloudDiskException { Code: not (Err.Offline or Err.NotAuthorized) }
                or UnauthorizedAccessException or IOException { HResult: unchecked((int)0x80070020) })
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
        return (copied, failed, kept);
    }

    /// <summary>
    /// Met à jour un fichier local en ne transférant que ses blocs différents. Ils sont tous reçus et vérifiés à part
    /// avant de toucher au fichier : une coupure du réseau le laisse intact.
    /// </summary>
    /// <remarks>shortcut: blocs comparés à la même position, à remplacer par une empreinte glissante si des jeux décalent leurs données.</remarks>
    /// <returns>Faux s'il vaut mieux copier tout le fichier : plus de la moitié a changé, ou l'hôte est antérieur à la version 0.1.7.</returns>
    static async Task<bool> PatchAsync(RemotePc pc, Item item, string target, Action<long, long> progress, CancellationToken ct)
    {
        var size = item.Entry.Size;
        long stamp = 0, offset = 0, ready = 0;
        var changed = new List<(long Offset, byte[] Hash)>();
        var buffer = GC.AllocateUninitializedArray<byte>(Wire.MaxBody);
        int LengthAt(long at) => (int)Math.Min(Wire.MaxBody, size - at);

        IEnumerable<Msg> Batches()
        {
            for (long at = 0; at < size; at += Wire.HashBatch) yield return new Msg { Op = "hashes", Path = item.RemotePath, Offset = at, Count = Wire.HashBatch };
        }
        using (var local = File.OpenHandle(target, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.Asynchronous))
        {
            try
            {
                await foreach (var batch in InOrderAsync(pc, Batches(), 4, ct))
                {
                    if (stamp == 0) stamp = batch.Stamp;
                    var blocks = (int)((Math.Min(Wire.HashBatch, size - offset) + Wire.MaxBody - 1) / Wire.MaxBody);
                    if (batch.Size != size || batch.Stamp != stamp || batch.Body.Length != blocks * SHA256.HashSizeInBytes) throw new CloudDiskException(Err.Changed);
                    foreach (var hash in batch.Body.Chunk(SHA256.HashSizeInBytes))
                    {
                        var length = LengthAt(offset);
                        var n = await HostFiles.FillAsync(local, buffer.AsMemory(0, length), offset, ct);
                        if (n == length && SHA256.HashData(buffer.AsSpan(0, n)).AsSpan().SequenceEqual(hash)) progress(ready += length, size);
                        else changed.Add((offset, hash));
                        offset += length;
                    }
                    if (changed.Count * (long)Wire.MaxBody > size / 2) return false;
                }
            }
            catch (CloudDiskException e) when (e.Code == Err.Protocol) { return false; }
        }

        await using var side = new FileStream(Path.Combine(Path.GetDirectoryName(target)!, "." + Guid.NewGuid().ToString("N") + ".clouddisk"),
            FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 0, FileOptions.Asynchronous | FileOptions.DeleteOnClose);
        var next = 0;
        await foreach (var block in InOrderAsync(pc, changed.Select(c => new Msg { Op = "read", Path = item.RemotePath, Offset = c.Offset, Count = Wire.MaxBody, Zip = pc.Compress }), BlocksInFlight, ct))
        {
            if (block.Size != size || block.Stamp != stamp || !SHA256.HashData(block.Body).AsSpan().SequenceEqual(changed[next++].Hash)) throw new CloudDiskException(Err.Changed);
            await side.WriteAsync(block.Body, ct);
            progress(ready += block.Body.Length, size);
        }

        // À partir d'ici, plus d'annulation : le fichier serait un mélange des deux versions.
        ct.ThrowIfCancellationRequested();
        using var file = File.OpenHandle(target, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var before = File.GetLastWriteTimeUtc(file);
        File.SetLastWriteTimeUtc(file, Unfinished);
        try { if (RandomAccess.GetLength(file) < size) RandomAccess.SetLength(file, size); }
        catch (IOException) { File.SetLastWriteTimeUtc(file, before); throw; } // Disque plein : rien n'a été modifié.
        side.Position = 0;
        foreach (var (at, _) in changed)
        {
            var part = buffer.AsMemory(0, LengthAt(at));
            await side.ReadExactlyAsync(part, CancellationToken.None);
            RandomAccess.Write(file, part.Span, at);
        }
        RandomAccess.SetLength(file, size);
        RandomAccess.FlushToDisk(file);
        File.SetLastWriteTimeUtc(file, item.Entry.Modified);
        return true;
    }

    /// <summary>Envoie les demandes à l'avance, <paramref name="inFlight"/> au plus, et rend les réponses dans l'ordre.</summary>
    static async IAsyncEnumerable<Msg> InOrderAsync(RemotePc pc, IEnumerable<Msg> requests, int inFlight, [EnumeratorCancellation] CancellationToken ct)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var waiting = new Queue<Task<Msg>>();
        try
        {
            foreach (var request in requests)
            {
                waiting.Enqueue(pc.RequestAsync(request, stop.Token));
                if (waiting.Count == inFlight) yield return await waiting.Dequeue();
            }
            while (waiting.Count > 0) yield return await waiting.Dequeue();
        }
        finally
        {
            stop.Cancel();
            await ((Task)Task.WhenAll(waiting)).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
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
