using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace CloudDisk.Core;

/// <summary>Description signée d'une version publiée.</summary>
public sealed record Release(string Version, string File, long Size, string Sha256)
{
    /// <summary>Nom du fichier publié à côté de l'installateur : une ligne de signature, puis la description.</summary>
    public const string FileName = "mise-a-jour.txt";

    public string Sign(ECDsa key)
    {
        var json = JsonSerializer.Serialize(this);
        return Convert.ToBase64String(key.SignData(Encoding.UTF8.GetBytes(json), HashAlgorithmName.SHA256)) + "\n" + json;
    }

    /// <summary>Lève CloudDiskException si la signature ou le contenu n'est pas valable.</summary>
    public static Release Verify(string text, byte[] publicKey)
    {
        try
        {
            var line = text.IndexOf('\n');
            using var key = ECDsa.Create();
            key.ImportSubjectPublicKeyInfo(publicKey, out _);
            var json = text[(line + 1)..];
            if (line > 0 && key.VerifyData(Encoding.UTF8.GetBytes(json), Convert.FromBase64String(text[..line].Trim()), HashAlgorithmName.SHA256)
                && JsonSerializer.Deserialize<Release>(json) is { Size: > 0 } release && PathGuard.IsValidName(release.File) && System.Version.TryParse(release.Version, out _))
                return release;
        }
        catch (Exception e) when (e is FormatException or JsonException or CryptographicException) { }
        throw new CloudDiskException(Err.BadUpdate);
    }
}

/// <summary>Recherche et télécharge les nouvelles versions. Rien n'est utilisé sans la signature de l'éditeur.</summary>
/// <param name="baseUrl">Adresse des versions, au format de GitHub : https://github.com/compte/projet/releases</param>
public sealed class Updater(string baseUrl, byte[] publicKey, Version current)
{
    const int MaxDescription = 16 * 1024;
    static readonly TimeSpan MaxSilence = TimeSpan.FromSeconds(30);
    static readonly HttpClient Http = new() { Timeout = Timeout.InfiniteTimeSpan, DefaultRequestHeaders = { { "User-Agent", "CloudDisk" } } };

    /// <summary>La version publiée si elle est plus récente que celle-ci, sinon null.</summary>
    public async Task<Release?> CheckAsync(CancellationToken ct = default)
    {
        using var time = CancellationTokenSource.CreateLinkedTokenSource(ct);
        time.CancelAfter(MaxSilence);
        try
        {
            using var response = await Http.GetAsync($"{baseUrl}/latest/download/{Release.FileName}", HttpCompletionOption.ResponseHeadersRead, time.Token);
            response.EnsureSuccessStatusCode();
            await using var stream = await response.Content.ReadAsStreamAsync(time.Token);
            var buffer = new byte[MaxDescription];
            var length = await stream.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, time.Token);
            var release = Release.Verify(Encoding.UTF8.GetString(buffer, 0, length), publicKey);
            // Une ancienne version, même bien signée, ne doit pas pouvoir être réinstallée.
            return Version.Parse(release.Version) > current ? release : null;
        }
        catch (Exception e) when (e is HttpRequestException or IOException or OperationCanceledException)
        {
            ct.ThrowIfCancellationRequested();
            throw new CloudDiskException(Err.NoUpdateServer, e);
        }
    }

    /// <summary>
    /// Télécharge l'installateur et vérifie son empreinte. Le fichier renvoyé reste ouvert :
    /// tant qu'il l'est, aucun autre programme ne peut le remplacer avant son lancement.
    /// Le contenu précédent de « folder » est effacé.
    /// </summary>
    public async Task<FileStream> DownloadAsync(Release release, string folder, Action<long, long> progress, CancellationToken ct = default)
    {
        // Windows refuse d'effacer un installateur encore ouvert : il partira la fois suivante, et chaque essai a son propre dossier.
        try { if (Directory.Exists(folder)) Directory.Delete(folder, true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        var path = Path.Combine(Directory.CreateDirectory(Path.Combine(folder, Guid.NewGuid().ToString("N"))).FullName, release.File);
        using var time = CancellationTokenSource.CreateLinkedTokenSource(ct);
        time.CancelAfter(MaxSilence);
        try
        {
            using var response = await Http.GetAsync($"{baseUrl}/download/v{release.Version}/{Uri.EscapeDataString(release.File)}", HttpCompletionOption.ResponseHeadersRead, time.Token);
            response.EnsureSuccessStatusCode();
            await using (var source = await response.Content.ReadAsStreamAsync(time.Token))
            await using (var target = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                var buffer = new byte[128 * 1024];
                long done = 0;
                int n;
                while ((n = await source.ReadAsync(buffer, time.Token)) > 0)
                {
                    time.CancelAfter(MaxSilence);
                    if ((done += n) > release.Size) throw new CloudDiskException(Err.BadUpdate);
                    await target.WriteAsync(buffer.AsMemory(0, n), ct);
                    progress(done, release.Size);
                }
            }
            var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (file.Length == release.Size && Convert.ToHexString(await SHA256.HashDataAsync(file, ct)).Equals(release.Sha256, StringComparison.OrdinalIgnoreCase)) return file;
            file.Dispose();
            throw new CloudDiskException(Err.BadUpdate);
        }
        catch (Exception e)
        {
            File.Delete(path);
            ct.ThrowIfCancellationRequested();
            if (e is HttpRequestException or OperationCanceledException) throw new CloudDiskException(Err.NoUpdateServer, e);
            throw;
        }
    }
}
