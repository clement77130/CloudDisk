using System.Text.Json;

namespace CloudDisk.Core;

[Flags]
public enum Rights { None = 0, Read = 1, Write = 2, Delete = 4, Full = Read | Write | Delete }

public sealed record Share(string Id, string Name, string Path);

/// <summary>Appareil autorisé à se connecter à ce PC.</summary>
public sealed class Device
{
    public required string Fingerprint { get; init; }
    public string Name { get; set; } = "";
    public DateTime AuthorizedUntil { get; set; }
    /// <summary>Droits par dossier. Un dossier absent est en lecture seule.</summary>
    public Dictionary<string, Rights> Rights { get; set; } = [];

    public Rights RightsOn(Share share) => Rights.GetValueOrDefault(share.Id, Core.Rights.Read);
}

/// <summary>PC auquel on s'est déjà connecté.</summary>
public sealed record KnownHost(string Fingerprint, string Name, string Address, int Port);

public sealed class ConfigData
{
    public string DeviceName { get; set; } = Environment.MachineName;
    public string Theme { get; set; } = "System";
    public int CodeMinutes { get; set; } = 10;
    public bool KeepSharingWhenClosed { get; set; } = true;
    public bool DriveEnabled { get; set; } = true;
    public bool DriveAllowsPrograms { get; set; }
    public bool AutoUpdate { get; set; } = true;
    public char DriveLetter { get; set; } = 'Z';
    public List<Share> Shares { get; set; } = [];
    public List<Device> Devices { get; set; } = [];
    public List<KnownHost> KnownHosts { get; set; } = [];
}

/// <summary>Configuration locale. Tout accès passe par Read ou Update, qui verrouillent.</summary>
public sealed class Config
{
    static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    readonly Lock _lock = new();
    readonly string _file;
    readonly ConfigData _data;

    public string Folder { get; }

    public Config(string folder)
    {
        Folder = folder;
        Directory.CreateDirectory(folder);
        _file = Path.Combine(folder, "config.json");
        _data = Load();
    }

    ConfigData Load()
    {
        if (!File.Exists(_file)) return new();
        try { return JsonSerializer.Deserialize<ConfigData>(File.ReadAllBytes(_file)) ?? new(); }
        catch (JsonException)
        {
            // Fichier abîmé : on le garde de côté et on repart sans aucun partage.
            File.Move(_file, _file + ".bad", overwrite: true);
            return new();
        }
    }

    public T Read<T>(Func<ConfigData, T> read) { lock (_lock) return read(_data); }

    public void Update(Action<ConfigData> change)
    {
        lock (_lock)
        {
            change(_data);
            var tmp = _file + ".tmp";
            File.WriteAllBytes(tmp, JsonSerializer.SerializeToUtf8Bytes(_data, Json));
            File.Move(tmp, _file, overwrite: true);
        }
    }
}