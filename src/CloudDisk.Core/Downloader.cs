using System.Security.Cryptography;

namespace CloudDisk.Core;

public static class Downloader
{
    const int BlocksInFlight = 16;

    /// <summary>
    /// Télécharge un fichier dans <paramref name="folder"/> et vérifie son empreinte SHA-256.
    /// N'écrase jamais un fichier existant : « nom (2) » est utilisé si besoin.
    /// </summary>
    /// <param name="progress">Reçoit (octets reçus, taille totale).</param>
    /// <returns>Chemin du fichier créé.</returns>
    public static async Task<string> FileAsync(RemotePc pc, string remotePath, string folder, Action<long, long> progress, CancellationToken ct)
    {
        var name = remotePath[(remotePath.LastIndexOf('/') + 1)..];
        if (!PathGuard.IsValidName(name)) throw new CloudDiskException(Err.BadPath);
        Directory.CreateDirectory(folder);
        var partial = Path.Combine(folder, $".{Guid.NewGuid():N}.clouddisk");
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var blocks = new Queue<Task<Msg>>();
        Task<Msg> Ask(long offset) => pc.RequestAsync(new Msg { Op = "read", Path = remotePath, Offset = offset, Count = Wire.BlockSize }, stop.Token);
        try
        {
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long stamp;
            await using (var file = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, useAsync: true))
            {
                var block = await Ask(0);
                stamp = block.Stamp;
                var size = block.Size;
                long received = 0, asked = Wire.BlockSize;
                while (true)
                {
                    // Le fichier a changé sur l'hôte pendant la copie : le résultat serait un mélange.
                    if (block.Stamp != stamp || block.Size != size || block.Body.Length != Math.Min(Wire.BlockSize, size - received))
                        throw new CloudDiskException(Err.Changed);
                    sha.AppendData(block.Body);
                    await file.WriteAsync(block.Body, ct);
                    received += block.Body.Length;
                    progress(received, size);
                    if (received >= size) break;
                    while (blocks.Count < BlocksInFlight && asked < size)
                    {
                        blocks.Enqueue(Ask(asked));
                        asked += Wire.BlockSize;
                    }
                    block = await blocks.Dequeue();
                }
            }
            var expected = await pc.RequestAsync(new Msg { Op = "hash", Path = remotePath }, ct);
            if (expected.Hash is null || !expected.Hash.AsSpan().SequenceEqual(sha.GetHashAndReset())) throw new CloudDiskException(Err.Changed);

            MarkAsDownloaded(partial);
            // À faire après la marque, dont l'écriture change la date.
            if (stamp > 0 && stamp < DateTime.MaxValue.Ticks) File.SetLastWriteTimeUtc(partial, new DateTime(stamp, DateTimeKind.Utc));
            return MoveToFreeName(partial, folder, name);
        }
        catch
        {
            stop.Cancel();
            await ((Task)Task.WhenAll(blocks)).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            File.Delete(partial);
            throw;
        }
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

    /// <summary>Fichiers d'un dossier distant, sous-dossiers compris, avec leur dossier local relatif.</summary>
    public static async IAsyncEnumerable<(string RemotePath, string RelativeFolder)> FilesInAsync(RemotePc pc, string remoteFolder, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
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
                    if (!e.IsFolder) yield return (remote, folder.Relative);
                    else if (folder.Depth < maxDepth) folders.Push((remote, Path.Combine(folder.Relative, e.Name), folder.Depth + 1));
                }
            }
        }
    }
}
