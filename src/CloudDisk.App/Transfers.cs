using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Windows.Threading;
using CloudDisk.Core;

namespace CloudDisk.App;

public sealed class Transfer(string name, bool wireless) : INotifyPropertyChanged
{
    readonly Stopwatch _clock = new();
    long _done, _total, _lastDone;
    double _lastTime, _speed;

    public event PropertyChangedEventHandler? PropertyChanged;
    public CancellationTokenSource Cancel { get; } = new();
    public string Name => name;
    public string Status { get; private set; } = "En attente";
    public double Percent => _total > 0 ? 100.0 * _done / _total : IsActive ? 0 : 100;
    public bool IsActive { get; private set; } = true;
    /// <summary>Copie de plus de 10 minutes en Wi-Fi : un câble ferait gagner beaucoup de temps.</summary>
    public bool ShowCableTip => IsActive && wireless && _speed > 1 && (_total - _done) / _speed > 600;

    public void Begin() => _clock.Start();
    public void Report(long done, long total) { Volatile.Write(ref _total, total); Volatile.Write(ref _done, done); }

    public void Refresh()
    {
        if (!IsActive || !_clock.IsRunning) return;
        long done = Volatile.Read(ref _done), total = Volatile.Read(ref _total);
        var time = _clock.Elapsed.TotalSeconds;
        if (time - _lastTime < 0.2) return;
        // Une reprise commence loin de zéro : la première mesure sert seulement de départ.
        var instant = _lastTime == 0 ? 0 : (done - _lastDone) / (time - _lastTime);
        _speed = _speed == 0 ? instant : 0.7 * _speed + 0.3 * instant;
        (_lastDone, _lastTime) = (done, total == 0 ? 0 : time);
        Status = total == 0 ? "Préparation…" : done == total ? "Finalisation…"
            : $"{Texts.Size(done)} sur {Texts.Size(total)} · {Percent:0} % · {Texts.Size((long)_speed)}/s"
              + (_speed > 1 ? $" · reste {Texts.Duration((total - done) / _speed)}" : "");
        PropertyChanged?.Invoke(this, new(null));
    }

    public void End(string status)
    {
        IsActive = false;
        Status = status;
        PropertyChanged?.Invoke(this, new(null));
    }
}

/// <summary>File des copies vers ce PC. À utiliser depuis le thread de l'interface.</summary>
public sealed class Transfers
{
    readonly SemaphoreSlim _parallel = new(2);
    readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(250) };

    public ObservableCollection<Transfer> Items { get; } = [];
    public bool AnyActive => Items.Any(t => t.IsActive);

    public Transfers()
    {
        _timer.Tick += (_, _) =>
        {
            foreach (var t in Items) t.Refresh();
            PowerState.StayAwake();
            if (!AnyActive) _timer.Stop();
        };
    }

    /// <summary>Copie un fichier. Renvoie son chemin local, ou null en cas d'échec ou d'annulation.</summary>
    public async Task<string?> DownloadAsync(RemotePc pc, string remotePath, string folder)
    {
        string? path = null;
        await RunAsync(pc, remotePath, async t => "Terminé · " + (path = await Downloader.FileAsync(pc, remotePath, folder, t.Report, t.Cancel.Token)));
        return path;
    }

    /// <summary>Copie un dossier entier, ou ce qui manque d'une copie précédente.</summary>
    /// <param name="update">Remplace aussi les fichiers plus anciens ici que sur l'autre PC.</param>
    public Task DownloadFolderAsync(RemotePc pc, string remotePath, string folder, bool update = false) => RunAsync(pc, remotePath, async t =>
    {
        var (copied, failed, kept) = await Downloader.FolderAsync(pc, remotePath, folder, t.Report, t.Cancel.Token, update);
        return failed.Count == 0 ? $"Terminé · {copied} fichier(s) {(update ? "à jour " : "")}dans {folder}" + (kept > 0 ? $" · {kept} gardé(s), plus récent(s) ici" : "")
            : $"Terminé, mais {failed.Count} fichier(s) non copié(s), par exemple {failed[0]}. Relancez la copie pour réessayer.";
    });

    async Task RunAsync(RemotePc pc, string remotePath, Func<Transfer, Task<string>> copy)
    {
        var transfer = new Transfer(remotePath[(remotePath.LastIndexOf('/') + 1)..], pc.IsWireless);
        Items.Add(transfer);
        _timer.Start();
        try
        {
            await _parallel.WaitAsync(transfer.Cancel.Token);
            try
            {
                transfer.Begin();
                transfer.End(await Task.Run(() => copy(transfer)));
            }
            finally { _parallel.Release(); }
        }
        catch (OperationCanceledException) { transfer.End("Annulé"); }
        catch (CloudDiskException e) when (e.Code == Err.Offline) { transfer.End("Connexion coupée · Relancez la même copie vers le même dossier : elle reprendra où elle s'est arrêtée."); }
        catch (Exception e) { transfer.End("Échec · " + Texts.Error(e)); }
    }

    public void ClearFinished()
    {
        foreach (var t in Items.Where(t => !t.IsActive).ToList()) Items.Remove(t);
    }
}
