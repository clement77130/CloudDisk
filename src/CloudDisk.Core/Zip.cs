using System.IO.Compression;

namespace CloudDisk.Core;

/// <summary>Compression à la volée des données lues, pour gagner du temps quand la liaison est lente.</summary>
public static class Zip
{
    /// <summary>Compresse le corps s'il y gagne au moins 10 % ; sinon, le laisse tel quel.</summary>
    public static void Pack(Msg msg)
    {
        if (msg.Body.Length < 1024) return;
        var small = GC.AllocateUninitializedArray<byte>(msg.Body.Length * 9 / 10);
        const int fastest = 1, window = 20; // Fenêtre de 1 Mo : la taille d'un bloc.
        if (!BrotliEncoder.TryCompress(msg.Body, small, out var length, fastest, window)) return;
        msg.Unzipped = msg.Body.Length;
        msg.Body = small[..length];
    }

    /// <summary>Rétablit le corps. La taille annoncée est vérifiée avant de réserver la mémoire.</summary>
    public static Msg Unpack(Msg msg)
    {
        if (msg.Unzipped == 0) return msg;
        if (msg.Unzipped is < 0 or > Wire.MaxBody) throw new CloudDiskException(Err.Protocol);
        var body = GC.AllocateUninitializedArray<byte>(msg.Unzipped);
        if (!BrotliDecoder.TryDecompress(msg.Body, body, out var length) || length != body.Length) throw new CloudDiskException(Err.Protocol);
        (msg.Body, msg.Unzipped) = (body, 0);
        return msg;
    }
}