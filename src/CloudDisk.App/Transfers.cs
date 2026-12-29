using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Windows.Threading;
using CloudDisk.Core;

namespace CloudDisk.App;

public sealed class Transfer(string name) : INotifyPropertyChanged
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

    public void Begin() => _clock.Start();
    public void Report(long done, long total) { Volatile.Write(ref _total, total); Volatile.Write(ref _done, done); }

    public void Refresh()
    {
        if (!IsActive || !_clock.IsRunning) return;
        long done = Volatile.Read(ref _done), total = Volatile.Read(ref _total);
        var time = _clock.Elapsed.TotalSeconds;
        if (time - _lastTime < 0.2) return;
        var instant = (done - _lastDone) / (time - _lastTime);
        _speed = _speed == 0 ? instant : 0.7 * _speed + 0.3 * instant;
        (_lastDone, _lastTime) = (done, time);
        Status = total > 0 && done == total ? "Vérification du fichier…"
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

/// <summary>File des téléchargements. À utiliser depuis le thread de l'interface.</summary>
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
            if (!AnyActive) _timer.Stop();
        };
    }

    /// <summary>Télécharge un fichier. Renvoie son chemin local, ou null en cas d'échec ou d'annulation.</summary>
    public async Task<string?> DownloadAsync(RemotePc pc, string remotePath, string folder)
    {
        var transfer = new Transfer(remotePath[(remotePath.LastIndexOf('/') + 1)..]);
        Items.Add(transfer);
        _timer.Start();
        try
        {
            await _parallel.WaitAsync(transfer.Cancel.Token);
            try
            {
                transfer.Begin();
                var path = await Task.Run(() => Downloader.FileAsync(pc, remotePath, folder, transfer.Report, transfer.Cancel.Token));
                transfer.End("Terminé et vérifié · " + path);
                return path;
            }
            finally { _parallel.Release(); }
        }
        catch (OperationCanceledException) { transfer.End("Annulé"); }
        catch (Exception e) { transfer.End("Échec · " + Texts.Error(e)); }
        return null;
    }

    public void ClearFinished()
    {
        foreach (var t in Items.Where(t => !t.IsActive).ToList()) Items.Remove(t);
    }
}
