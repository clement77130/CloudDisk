using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace CloudDisk.Core;

/// <summary>Connexion ouverte vers un PC distant.</summary>
public sealed class RemotePc : IAsyncDisposable
{
    static readonly TimeSpan ConnectTime = TimeSpan.FromSeconds(5), HandshakeTime = TimeSpan.FromSeconds(10);

    /// <summary>Une liaison ouverte. Le PC distant peut en changer, du Wi-Fi vers un câble, sans que ses utilisateurs le voient.</summary>
    sealed record Line(SslStream Tls, KnownHost Host, Discovery.Link? Link)
    {
        public readonly SemaphoreSlim WriteLock = new(1);
        public readonly CancellationTokenSource Closed = new();
        public void Close() { Closed.Cancel(); Tls.Dispose(); }
    }

    readonly ConcurrentDictionary<long, (TaskCompletionSource<Msg> Answer, Line Line)> _waiting = new();
    /// <summary>Protège le choix de la liaison : aucune demande ne doit partir sur une liaison déjà vidée.</summary>
    readonly Lock _lock = new();
    Line _line;
    long _nextId;
    int _ended;

    public KnownHost Host => _line.Host;
    public bool IsConnected => _ended == 0;
    /// <summary>La connexion part de ce PC en Wi-Fi.</summary>
    public bool IsWireless => _line.Link is { Wireless: true };
    /// <summary>Demande des données compressées. Inutile au-delà de 1 Gb/s : le processeur deviendrait le frein.</summary>
    public bool Compress { get => _compress ?? _line.Link is { Wireless: true } or { Speed: <= 1_000_000_000 }; set => _compress = value; }
    bool? _compress;
    /// <summary>Déclenché une fois, à la fin de la connexion, depuis un thread quelconque.</summary>
    public event Action? Closed;

    RemotePc(Line line)
    {
        _line = line;
        _ = ReceiveAsync(line);
    }

    /// <summary>Passe sur un câble plus rapide que la liaison actuelle, s'il y en a un. Les copies en cours continuent.</summary>
    public async Task<bool> UseFasterLinkAsync(X509Certificate2 identity, CancellationToken ct = default)
    {
        var now = _line.Link;
        if (!IsConnected || !Discovery.Links().Exists(l => IsFaster(now, l))) return false;
        foreach (var host in await Discovery.FindAsync(Host.Fingerprint, ct))
        {
            if (!Discovery.Links().Exists(l => IsFaster(now, l) && l.Reaches(host.Address))) continue;
            // Windows choisit la carte : on vérifie après coup que c'est bien le câble.
            try { if (await MoveToAsync(host, identity, l => IsFaster(now, l), ct)) return true; }
            catch (CloudDiskException) { /* La liaison actuelle reste en service. */ }
        }
        return false;
    }

    public static bool IsFaster(Discovery.Link? now, Discovery.Link? next) =>
        now is not null && next is { Wireless: false } && !next.Address.Equals(now.Address) && (now.Wireless || next.Speed > now.Speed);

    internal async Task<bool> MoveToAsync(IPEndPoint host, X509Certificate2 identity, Func<Discovery.Link?, bool> accept, CancellationToken ct)
    {
        var next = await OpenAsync(host, identity, "", null, Host.Fingerprint, () => { }, ct);
        Line old;
        lock (_lock)
        {
            old = _line;
            if (!IsConnected || !accept(next.Link)) { next.Close(); return false; }
            _line = next;
        }
        _ = ReceiveAsync(next);
        // L'ancienne liaison finit de répondre à ses demandes, puis se ferme.
        _ = Task.Run(async () =>
        {
            while (_waiting.Values.Any(w => w.Line == old)) await Task.Delay(50);
            old.Close();
        }, CancellationToken.None);
        return true;
    }

    /// <summary>Première connexion, avec un code. <paramref name="address"/> remplace la recherche automatique.</summary>
    public static async Task<RemotePc> PairAsync(X509Certificate2 identity, string myName, AccessCode code, IPEndPoint? address, Action onWaitingApproval, CancellationToken ct)
    {
        var hosts = address is not null ? [address] : await Discovery.FindAsync(code.Locator, ct);
        // Deux PC peuvent, rarement, avoir le même début de code : on essaie chacun.
        CloudDiskException error = new(Err.Offline);
        foreach (var host in hosts)
        {
            try { return new RemotePc(await OpenAsync(host, identity, myName, code, null, onWaitingApproval, ct)); }
            catch (CloudDiskException e) when (e.Code is Err.BadCode or Err.Offline or Err.Impostor or Err.Protocol) { error = e; }
        }
        throw error;
    }

    /// <summary>Reconnexion à un PC qui a déjà autorisé cet appareil.</summary>
    public static async Task<RemotePc> ResumeAsync(X509Certificate2 identity, KnownHost known, CancellationToken ct)
    {
        var hosts = await Discovery.FindAsync(known.Fingerprint, ct);
        if (hosts.Count == 0) hosts.Add(new IPEndPoint(IPAddress.Parse(known.Address), known.Port));
        CloudDiskException error = new(Err.Offline);
        foreach (var host in hosts)
        {
            try { return new RemotePc(await OpenAsync(host, identity, "", null, known.Fingerprint, () => { }, ct)); }
            catch (CloudDiskException e) when (e.Code is Err.Offline or Err.Impostor or Err.Protocol) { error = e; }
        }
        throw error;
    }

    static async Task<Line> OpenAsync(IPEndPoint host, X509Certificate2 identity, string myName, AccessCode? code, string? expectedFingerprint, Action onWaitingApproval, CancellationToken ct)
    {
        var socket = new Socket(host.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        SslStream? tls = null;
        try
        {
            using var time = CancellationTokenSource.CreateLinkedTokenSource(ct);
            time.CancelAfter(ConnectTime);
            await socket.ConnectAsync(host, time.Token);
            time.CancelAfter(HandshakeTime);
            HostService.Tune(socket);
            tls = new SslStream(new NetworkStream(socket, ownsSocket: true));
            await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = "CloudDisk",
                ClientCertificates = [identity],
                LocalCertificateSelectionCallback = (_, _, _, _, _) => identity,
                AllowTlsResume = false,
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                // Certificat autosigné : comparé à l'empreinte connue, ou vérifié juste après grâce au code.
                RemoteCertificateValidationCallback = (_, certificate, _, _) =>
                    certificate is not null && (expectedFingerprint is null || Identity.Fingerprint(certificate) == expectedFingerprint),
            }, time.Token);
            HostService.RequireModernTls(tls);

            var hostFingerprint = Identity.Fingerprint(tls.RemoteCertificate!);
            var hello = Check(await Wire.ReadAsync(tls, time.Token));
            if (code is null) await Wire.WriteAsync(tls, new Msg { Op = "resume" }, time.Token);
            else
            {
                var mine = Identity.Fingerprint(identity);
                var nonce = AccessCode.NewNonce();
                await Wire.WriteAsync(tls, new Msg
                {
                    Op = "pair", Name = myName, Nonce = nonce, Proof = code.Proof("client", hello.Nonce ?? "", nonce, hostFingerprint, mine),
                }, time.Token);
                var pending = Check(await Wire.ReadAsync(tls, time.Token));
                // Le PC doit prouver qu'il connaît lui aussi le code, avec le certificat que nous voyons.
                if (pending.Proof is null || !CryptographicOperations.FixedTimeEquals(pending.Proof, code.Proof("host", hello.Nonce ?? "", nonce, hostFingerprint, mine)))
                    throw new CloudDiskException(Err.Impostor);
                onWaitingApproval();
            }
            // L'attente de l'accord du propriétaire n'est limitée que par l'hôte et par l'utilisateur.
            var accepted = Check(await Wire.ReadAsync(tls, code is null ? time.Token : ct));
            return new Line(tls, new KnownHost(hostFingerprint, Wire.CleanName(accepted.Name), host.Address.ToString(), host.Port),
                Discovery.Links().Find(l => l.Address.Equals(((IPEndPoint)socket.LocalEndPoint!).Address)));
        }
        catch (Exception e)
        {
            if (tls is not null) await tls.DisposeAsync();
            socket.Dispose();
            ct.ThrowIfCancellationRequested();
            throw e switch
            {
                CloudDiskException => e,
                AuthenticationException when expectedFingerprint is not null => new CloudDiskException(Err.Impostor, e),
                _ => new CloudDiskException(Err.Offline, e),
            };
        }
    }

    static Msg Check(Msg msg) => msg.Error is null ? msg : throw new CloudDiskException(msg.Error);

    /// <summary>Envoie une demande et attend sa réponse. Lève CloudDiskException en cas de refus ou de coupure.</summary>
    public async Task<Msg> RequestAsync(Msg request, CancellationToken ct = default)
    {
        request.Id = Interlocked.Increment(ref _nextId);
        var answer = new TaskCompletionSource<Msg>(TaskCreationOptions.RunContinuationsAsynchronously);
        Line line;
        lock (_lock) _waiting[request.Id] = (answer, line = _line);
        try
        {
            if (!IsConnected) throw new CloudDiskException(Err.Offline);
            await SendAsync(line, request, ct);
            return Zip.Unpack(Check(await answer.Task.WaitAsync(ct)));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            _ = SendAsync(line, new Msg { Op = "cancel", Offset = request.Id }, CancellationToken.None)
                .ContinueWith(t => _ = t.Exception, TaskScheduler.Default);
            throw;
        }
        finally { _waiting.TryRemove(request.Id, out _); }
    }

    async Task SendAsync(Line line, Msg msg, CancellationToken ct)
    {
        await line.WriteLock.WaitAsync(ct);
        // Une fois commencé, un message doit partir en entier : seul l'arrêt de la connexion l'interrompt.
        try { await Wire.WriteAsync(line.Tls, msg, line.Closed.Token); }
        catch (Exception e) when (e is IOException or ObjectDisposedException or OperationCanceledException)
        {
            Lose(line);
            throw new CloudDiskException(Err.Offline, e);
        }
        finally { line.WriteLock.Release(); }
    }

    async Task ReceiveAsync(Line line)
    {
        try
        {
            while (true)
            {
                var msg = await Wire.ReadAsync(line.Tls, line.Closed.Token);
                if (_waiting.TryGetValue(msg.Id, out var waiting)) waiting.Answer.TrySetResult(msg);
            }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or OperationCanceledException or CloudDiskException) { Lose(line); }
    }

    /// <summary>Une liaison est coupée. Si elle a déjà été remplacée, seules ses dernières demandes échouent.</summary>
    void Lose(Line line)
    {
        bool current;
        lock (_lock) current = line == _line;
        if (current) { End(); return; }
        foreach (var w in _waiting.Values.Where(w => w.Line == line)) w.Answer.TrySetException(new CloudDiskException(Err.Offline));
    }

    void End()
    {
        lock (_lock)
        {
            if (Interlocked.Exchange(ref _ended, 1) != 0) return;
            _line.Close();
        }
        foreach (var w in _waiting.Values) w.Answer.TrySetException(new CloudDiskException(Err.Offline));
        Closed?.Invoke();
    }

    public ValueTask DisposeAsync()
    {
        End();
        return ValueTask.CompletedTask;
    }

    /// <summary>Une page du contenu d'un dossier. Les noms dangereux envoyés par l'hôte sont écartés.</summary>
    public async Task<(List<Entry> Entries, int Received, bool More, Rights Rights)> ListAsync(string path, long offset, CancellationToken ct = default)
    {
        var page = await RequestAsync(new Msg { Op = "list", Path = path, Offset = offset }, ct);
        var entries = page.Entries ?? [];
        return (entries.Where(e => PathGuard.IsValidName(e.Name)).ToList(), entries.Count, page.More && entries.Count > 0, page.Rights);
    }

    public async Task<(List<Entry> Entries, bool More)> SearchAsync(string path, string text, CancellationToken ct = default)
    {
        var found = await RequestAsync(new Msg { Op = "search", Path = path, Name = text }, ct);
        return ((found.Entries ?? []).Where(e => PathGuard.IsValidName(e.Name) && e.Path is not null).ToList(), found.More);
    }

    public Task CreateFolderAsync(string parent, string name) => RequestAsync(new Msg { Op = "mkdir", Path = parent, Name = name });
    public Task RenameAsync(string path, string name) => RequestAsync(new Msg { Op = "rename", Path = path, Name = name });
    public Task DeleteAsync(string path) => RequestAsync(new Msg { Op = "delete", Path = path });
}
