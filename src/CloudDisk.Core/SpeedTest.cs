using System.Diagnostics;
using System.Security.Cryptography;

namespace CloudDisk.Core;

/// <summary>Mesure ce qui limite une copie : la liaison entre les deux PC, ou le disque de celui-ci.</summary>
public static class SpeedTest
{
    static readonly TimeSpan NetworkTime = TimeSpan.FromSeconds(5), DiskTime = TimeSpan.FromSeconds(3);

    /// <returns>Octets par seconde. Le disque vaut 0 s'il n'a pas pu être mesuré.</returns>
    public static async Task<(double Network, double Disk)> RunAsync(RemotePc pc, string folder, CancellationToken ct) =>
        (await NetworkAsync(pc, ct), await DiskAsync(folder, ct));

    static async Task<double> NetworkAsync(RemotePc pc, CancellationToken ct)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        // Comme une vraie copie : mêmes blocs, même nombre en attente.
        Task<Msg> Ask() => pc.RequestAsync(new Msg { Op = "speed", Count = Wire.MaxBody }, stop.Token);
        var blocks = new Queue<Task<Msg>>();
        long received = 0;
        await Ask();
        var clock = Stopwatch.StartNew();
        try
        {
            while (clock.Elapsed < NetworkTime)
            {
                while (blocks.Count < 16) blocks.Enqueue(Ask());
                received += (await blocks.Dequeue()).Body.Length;
            }
            return received / clock.Elapsed.TotalSeconds;
        }
        finally
        {
            stop.Cancel();
            await ((Task)Task.WhenAll(blocks)).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    static async Task<double> DiskAsync(string folder, CancellationToken ct)
    {
        var data = RandomNumberGenerator.GetBytes(8 * Wire.MaxBody);
        try
        {
            // WriteThrough : sans lui, on mesurerait la mémoire de Windows et non le disque.
            await using var file = new FileStream(Path.Combine(folder, "." + Guid.NewGuid().ToString("N") + ".clouddisk"), new FileStreamOptions
            {
                Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None, BufferSize = 0,
                Options = FileOptions.Asynchronous | FileOptions.WriteThrough | FileOptions.DeleteOnClose,
            });
            var clock = Stopwatch.StartNew();
            long written = 0;
            // Réécrit les mêmes 512 Mo : le test ne remplit pas le disque.
            for (; clock.Elapsed < DiskTime; written += data.Length)
            {
                file.Position = written % (512L * Wire.MaxBody);
                await file.WriteAsync(data, ct);
            }
            return written / clock.Elapsed.TotalSeconds;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return 0; }
    }
}