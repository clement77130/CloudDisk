using System.Buffers;
using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CloudDisk.Core;

public static class Err
{
    public const string BadCode = "badCode", Expired = "expired", TooMany = "tooMany", Refused = "refused", NoAnswer = "noAnswer",
        NotAuthorized = "notAuthorized", Denied = "denied", NotFound = "notFound", Exists = "exists", Busy = "busy",
        BadPath = "badPath", Changed = "changed", Io = "io", Offline = "offline", Impostor = "impostor", Protocol = "protocol",
        BadUpdate = "badUpdate", NoUpdateServer = "noUpdateServer", Full = "full", NotEmpty = "notEmpty";
}

public sealed class CloudDiskException(string code, Exception? inner = null) : Exception(code, inner)
{
    public string Code => Message;
}

public sealed record Entry(string Name, bool IsFolder, long Size, DateTime Modified, string? Path = null);

/// <summary>Message du protocole : un en-tête JSON et, pour les données de fichier, un corps binaire.</summary>
public sealed class Msg
{
    public long Id { get; set; }
    public string? Op { get; set; }
    public string? Error { get; set; }
    public string? Path { get; set; }
    public string? Name { get; set; }
    /// <summary>Nouveau chemin d'un élément déplacé.</summary>
    public string? Target { get; set; }
    public string? Nonce { get; set; }
    public byte[]? Proof { get; set; }
    public byte[]? Hash { get; set; }
    public long Offset { get; set; }
    public int Count { get; set; }
    /// <summary>Le demandeur accepte un corps compressé. Ignoré par un hôte plus ancien que la version 0.1.7.</summary>
    public bool Zip { get; set; }
    /// <summary>Taille d'origine d'un corps compressé ; 0 s'il ne l'est pas.</summary>
    public int Unzipped { get; set; }
    public long Size { get; set; }
    public long Stamp { get; set; }
    public bool More { get; set; }
    public Rights Rights { get; set; }
    public List<Entry>? Entries { get; set; }
    [JsonIgnore] public byte[] Body { get; set; } = [];
}

public static class Wire
{
    public const int BlockSize = 64 * 1024;
    /// <summary>Plus grand morceau de fichier accepté dans un message, pour les transferts rapides.</summary>
    public const int MaxBody = 1024 * 1024;
    /// <summary>Partie de fichier dont on demande les empreintes en une fois, une par bloc de <see cref="MaxBody"/>.</summary>
    public const int HashBatch = 16 * MaxBody;
    public const int PageSize = 500;
    const int MaxHeader = 1024 * 1024;
    static readonly JsonSerializerOptions Json = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault };

    public static async Task WriteAsync(Stream stream, Msg msg, CancellationToken ct)
    {
        var header = JsonSerializer.SerializeToUtf8Bytes(msg, Json);
        var size = 8 + header.Length + msg.Body.Length;
        var buffer = ArrayPool<byte>.Shared.Rent(size);
        try
        {
            BinaryPrimitives.WriteInt32LittleEndian(buffer, header.Length);
            BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(4), msg.Body.Length);
            header.CopyTo(buffer, 8);
            msg.Body.CopyTo(buffer, 8 + header.Length);
            await stream.WriteAsync(buffer.AsMemory(0, size), ct);
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    /// <summary>Lit un message. <paramref name="maxHeader"/> est réduit tant que l'autre PC n'est pas authentifié.</summary>
    public static async Task<Msg> ReadAsync(Stream stream, CancellationToken ct, int maxHeader = MaxHeader)
    {
        var sizes = new byte[8];
        await stream.ReadExactlyAsync(sizes, ct);
        var headerSize = BinaryPrimitives.ReadInt32LittleEndian(sizes);
        var bodySize = BinaryPrimitives.ReadInt32LittleEndian(sizes.AsSpan(4));
        if (headerSize is <= 0 || headerSize > maxHeader || bodySize is < 0 or > MaxBody || (bodySize > 0 && maxHeader < MaxHeader))
            throw new CloudDiskException(Err.Protocol);
        var header = new byte[headerSize];
        await stream.ReadExactlyAsync(header, ct);
        var body = bodySize == 0 ? [] : GC.AllocateUninitializedArray<byte>(bodySize);
        await stream.ReadExactlyAsync(body, ct);
        try
        {
            var msg = JsonSerializer.Deserialize<Msg>(header, Json) ?? throw new CloudDiskException(Err.Protocol);
            msg.Body = body;
            return msg;
        }
        catch (JsonException e) { throw new CloudDiskException(Err.Protocol, e); }
    }

    /// <summary>Nom reçu d'un autre PC, nettoyé pour l'affichage.</summary>
    public static string CleanName(string? name)
    {
        var clean = new string((name ?? "").Where(c => char.IsLetterOrDigit(c) || c is ' ' or '-' or '_' or '.' or '\'').Take(40).ToArray()).Trim();
        return clean.Length > 0 ? clean : "PC sans nom";
    }
}