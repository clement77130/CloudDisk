using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace CloudDisk.Core;

/// <summary>Demande de connexion soumise au propriétaire.</summary>
public sealed record AccessRequest(string Fingerprint, string DeviceName, IPAddress Address);

public sealed class Session(Device device, IPAddress address, Action close)
{
    long _sent, _awake;
    public string Fingerprint { get; } = device.Fingerprint;
    public string DeviceName { get; } = device.Name;
    public IPAddress Address { get; } = address;
    public DateTime ConnectedAt { get; } = DateTime.Now;
    public long BytesSent => Interlocked.Read(ref _sent);
    /// <summary>Dernier fichier lu, et moment de cette lecture.</summary>
    public (string? File, DateTime At) LastRead { get; private set; }
    public void Close() => close();

    internal void Track(Msg request, Msg response)
    {
        if (request.Op is not ("read" or "hashes") || response.Error is not null) return;
        Interlocked.Add(ref _sent, response.Body.Length);
        if (Environment.TickCount64 - _awake > 10_000)
        {
            _awake = Environment.TickCount64;
            PowerState.StayAwake();
        }
        LastRead = (request.Path![(request.Path!.LastIndexOf('/') + 1)..], DateTime.Now);
    }
}

/// <summary>Partage de ce PC : écoute, codes, approbation et sessions.</summary>
public sealed class HostService(Config config, X509Certificate2 identity, Journal journal, Func<AccessRequest, CancellationToken, Task<Dictionary<string, Rights>?>> approve)
{
    public const int PreferredPort = 47821;
    const int MaxUnauthenticated = 16, MaxFailuresPerAddress = 5, MaxFailuresPerCode = 20, MaxParallelRequests = 32;
    static readonly TimeSpan HandshakeTime = TimeSpan.FromSeconds(10), ApprovalTime = TimeSpan.FromMinutes(2),
        BlockTime = TimeSpan.FromMinutes(5), AuthorizationTime = TimeSpan.FromDays(30);

    readonly Lock _lock = new();
    readonly HostFiles _files = new(config, journal);
    readonly string _fingerprint = Identity.Fingerprint(identity);
    readonly ConcurrentDictionary<Session, byte> _sessions = new();
    readonly Dictionary<IPAddress, (int Count, DateTime Last)> _failures = [];
    readonly SemaphoreSlim _unauthenticated = new(MaxUnauthenticated);
    CancellationTokenSource? _stop;
    TcpListener? _listener;
    AccessCode? _code;
    DateTime _codeExpires;
    int _codeFailures;

    /// <summary>Déclenché à chaque changement d'état, depuis un thread quelconque.</summary>
    public event Action? Changed;
    /// <summary>Message destiné au propriétaire.</summary>
    public event Action<string>? Notice;

    public bool IsRunning => _stop is not null;
    public int Port { get; private set; }
    public ICollection<Session> Sessions => _sessions.Keys;

    /// <summary>Code utilisable et son échéance (UTC), ou null.</summary>
    public (string Text, DateTime Expires)? Code
    {
        get { lock (_lock) return _code is not null && _codeExpires > DateTime.UtcNow ? (_code.Text, _codeExpires) : null; }
    }

    public void Start(IPAddress? bind = null)
    {
        if (IsRunning) return;
        bind ??= IPAddress.Any;
        var listener = new TcpListener(bind, PreferredPort) { ExclusiveAddressUse = true };
        try { listener.Start(); }
        catch (SocketException)
        {
            listener = new TcpListener(bind, 0);
            listener.Start();
        }
        Socket udp;
        try { udp = Discovery.Listen(bind); }
        catch { listener.Stop(); throw; }

        _listener = listener;
        Port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var stop = _stop = new CancellationTokenSource();
        stop.Token.Register(udp.Dispose);
        _ = Discovery.AnswerAsync(udp, IsMe, Port, stop.Token);
        _ = AcceptAsync(listener, stop.Token);
        journal.Write("Partage activé");
        Changed?.Invoke();
    }

    public void Stop()
    {
        if (_stop is not { } stop) return;
        _stop = null;
        RevokeCode();
        stop.Cancel();
        _listener!.Stop();
        journal.Write("Partage arrêté");
        Changed?.Invoke();
    }

    bool IsMe(string wanted)
    {
        lock (_lock) return wanted == _fingerprint || wanted == _code?.Locator;
    }

    public void NewCode(TimeSpan? lifetime = null)
    {
        var code = AccessCode.Generate();
        lock (_lock)
        {
            _code = code;
            _codeExpires = DateTime.UtcNow + (lifetime ?? TimeSpan.FromMinutes(config.Read(d => d.CodeMinutes)));
            _codeFailures = 0;
        }
        Changed?.Invoke();
    }

    public void RevokeCode()
    {
        lock (_lock) _code = null;
        Changed?.Invoke();
    }

    /// <summary>Retire l'autorisation d'un appareil et coupe ses connexions en cours.</summary>
    public void Revoke(string fingerprint)
    {
        config.Update(d => d.Devices.RemoveAll(x => x.Fingerprint == fingerprint));
        foreach (var s in Sessions.Where(s => s.Fingerprint == fingerprint)) s.Close();
        journal.Write("Accès révoqué", fingerprint[..8]);
        Changed?.Invoke();
    }

    async Task AcceptAsync(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var socket = await listener.AcceptSocketAsync(ct);
                if (Discovery.IsLocal(((IPEndPoint)socket.RemoteEndPoint!).Address) && _unauthenticated.Wait(0, CancellationToken.None))
                    _ = ServeAsync(socket, ct);
                else socket.Dispose();
            }
            catch (OperationCanceledException) { return; }
            catch (ObjectDisposedException) { return; }
            catch (SocketException) { await Task.Delay(100, CancellationToken.None); }
        }
    }

    async Task ServeAsync(Socket socket, CancellationToken stop)
    {
        var slotHeld = true;
        try
        {
            using var close = CancellationTokenSource.CreateLinkedTokenSource(stop);
            var address = ((IPEndPoint)socket.RemoteEndPoint!).Address;
            Tune(socket);
            await using var tls = new SslStream(new NetworkStream(socket, ownsSocket: true));

            using var handshake = CancellationTokenSource.CreateLinkedTokenSource(close.Token);
            handshake.CancelAfter(HandshakeTime);
            await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
            {
                ServerCertificate = identity,
                ClientCertificateRequired = true,
                AllowTlsResume = false,
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                // Certificats autosignés : l'identité est vérifiée ensuite, par empreinte ou par le code.
                RemoteCertificateValidationCallback = (_, certificate, _, _) => certificate is not null,
            }, handshake.Token);
            RequireModernTls(tls);

            var fingerprint = Identity.Fingerprint(tls.RemoteCertificate!);
            var nonce = AccessCode.NewNonce();
            await Wire.WriteAsync(tls, new Msg { Nonce = nonce, Name = DeviceName }, handshake.Token);
            var first = await Wire.ReadAsync(tls, handshake.Token, maxHeader: 4096);

            Task<Msg>? pending = null;
            Device? device;
            if (first.Op == "pair")
                (device, pending) = await PairAsync(tls, first, nonce, fingerprint, address, close.Token);
            else
            {
                device = config.Read(d => d.Devices.Find(x => x.Fingerprint == fingerprint && x.AuthorizedUntil > DateTime.UtcNow));
                if (device is null) await Wire.WriteAsync(tls, new Msg { Error = Err.NotAuthorized }, handshake.Token);
            }
            if (device is null) return;

            _unauthenticated.Release();
            slotHeld = false;
            var session = new Session(device, address, close.Cancel);
            // Un appareil qui passe du Wi-Fi au câble a deux sessions un instant : ce n'est ni une arrivée, ni un départ.
            bool HasOther() => Sessions.Any(s => s != session && s.Fingerprint == fingerprint);
            _sessions[session] = 0;
            try
            {
                // La révocation a pu tomber juste avant l'enregistrement de la session : HostFiles revérifie à chaque opération.
                journal.Write("Connexion", device.Name, address.ToString());
                if (!HasOther()) Notice?.Invoke($"{device.Name} est connecté à votre ordinateur.");
                Changed?.Invoke();
                await Wire.WriteAsync(tls, new Msg { Op = "accepted", Name = DeviceName }, close.Token);
                await RunAsync(tls, session, pending, close.Token);
            }
            finally
            {
                _sessions.TryRemove(session, out _);
                journal.Write("Déconnexion", device.Name);
                if (!HasOther()) Notice?.Invoke($"{device.Name} s'est déconnecté.");
                Changed?.Invoke();
            }
        }
        catch (Exception e) when (e is IOException or AuthenticationException or OperationCanceledException or CloudDiskException or SocketException or ObjectDisposedException)
        {
            // Fin normale : l'autre PC est parti, ou la session a été coupée.
        }
        catch (Exception e) { journal.Write("Erreur interne", detail: e.GetType().Name + " " + e.Message); }
        finally
        {
            socket.Dispose();
            if (slotHeld) _unauthenticated.Release();
        }
    }

    string DeviceName => config.Read(d => d.DeviceName);

    async Task<(Device?, Task<Msg>?)> PairAsync(Stream tls, Msg request, string nonce, string fingerprint, IPAddress address, CancellationToken ct)
    {
        var (error, code) = CheckCode(request, nonce, fingerprint, address);
        if (error is not null)
        {
            journal.Write("Code refusé", Wire.CleanName(request.Name), $"{address} {error}");
            await Wire.WriteAsync(tls, new Msg { Error = error }, ct);
            return default;
        }
        var name = Wire.CleanName(request.Name);
        await Wire.WriteAsync(tls, new Msg { Op = "pending", Proof = code!.Proof("host", nonce, request.Nonce!, _fingerprint, fingerprint) }, ct);

        // Le client n'envoie rien avant la réponse : si cette lecture se termine, c'est qu'il est parti.
        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(ct);
        waiting.CancelAfter(ApprovalTime);
        var next = Wire.ReadAsync(tls, ct);
        _ = next.ContinueWith(t => { _ = t.Exception; try { waiting.Cancel(); } catch (ObjectDisposedException) { } }, TaskScheduler.Default);

        Dictionary<string, Rights>? rights;
        try { rights = await approve(new(fingerprint, name, address), waiting.Token).WaitAsync(waiting.Token); }
        catch (OperationCanceledException) when (!next.IsCompleted && !ct.IsCancellationRequested)
        {
            await Wire.WriteAsync(tls, new Msg { Error = Err.NoAnswer }, ct);
            return default;
        }
        if (rights is null)
        {
            journal.Write("Demande refusée", name, address.ToString());
            await Wire.WriteAsync(tls, new Msg { Error = Err.Refused }, ct);
            return default;
        }

        lock (_lock)
        {
            // Le code ne sert qu'une fois. S'il a été révoqué pendant l'attente, la demande tombe avec lui.
            if (_code != code) rights = null;
            else _code = null;
        }
        if (rights is null)
        {
            await Wire.WriteAsync(tls, new Msg { Error = Err.Expired }, ct);
            return default;
        }
        var device = new Device { Fingerprint = fingerprint, Name = name, AuthorizedUntil = DateTime.UtcNow + AuthorizationTime, Rights = rights };
        config.Update(d =>
        {
            d.Devices.RemoveAll(x => x.Fingerprint == fingerprint);
            d.Devices.Add(device);
        });
        return (device, next);
    }

    (string? Error, AccessCode? Code) CheckCode(Msg request, string nonce, string fingerprint, IPAddress address)
    {
        lock (_lock)
        {
            var now = DateTime.UtcNow;
            foreach (var old in _failures.Where(f => now - f.Value.Last > BlockTime).Select(f => f.Key).ToList()) _failures.Remove(old);
            var failures = _failures.GetValueOrDefault(address).Count;
            if (failures >= MaxFailuresPerAddress) return (Err.TooMany, null);
            if (_code is not null && _codeExpires <= now) return (Err.Expired, null);
            if (_code is not null && request.Nonce is { Length: 64 } && request.Proof is not null
                && CryptographicOperations.FixedTimeEquals(request.Proof, _code.Proof("client", nonce, request.Nonce, _fingerprint, fingerprint)))
                return (null, _code);

            _failures[address] = (failures + 1, now);
            if (_code is not null && ++_codeFailures >= MaxFailuresPerCode)
            {
                _code = null;
                Notice?.Invoke("Trop d'essais avec un mauvais code. Par sécurité, le code a été annulé.");
                Changed?.Invoke();
            }
            return (Err.BadCode, null);
        }
    }

    async Task RunAsync(Stream tls, Session session, Task<Msg>? pending, CancellationToken ct)
    {
        using var writeLock = new SemaphoreSlim(1);
        using var parallel = new SemaphoreSlim(MaxParallelRequests);
        using var ended = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var running = new ConcurrentDictionary<long, CancellationTokenSource>();
        var tasks = new ConcurrentDictionary<Task, byte>();
        try
        {
            while (true)
            {
                var request = await (pending ?? Wire.ReadAsync(tls, ct));
                pending = null;
                if (request.Op == "cancel")
                {
                    if (running.TryGetValue(request.Offset, out var target)) try { target.Cancel(); } catch (ObjectDisposedException) { }
                    continue;
                }
                await parallel.WaitAsync(ct);
                var cancel = CancellationTokenSource.CreateLinkedTokenSource(ended.Token);
                if (!running.TryAdd(request.Id, cancel)) throw new CloudDiskException(Err.Protocol);
                var task = Task.Run(async () =>
                {
                    try
                    {
                        var response = await _files.HandleAsync(session.Fingerprint, request, cancel.Token);
                        response.Id = request.Id;
                        session.Track(request, response);
                        await writeLock.WaitAsync(ended.Token);
                        try { await Wire.WriteAsync(tls, response, ended.Token); }
                        finally { writeLock.Release(); }
                    }
                    catch (OperationCanceledException) { }
                    catch (IOException) { session.Close(); }
                    finally
                    {
                        running.TryRemove(request.Id, out _);
                        cancel.Dispose();
                        parallel.Release();
                    }
                }, CancellationToken.None);
                tasks[task] = 0;
                _ = task.ContinueWith(t => tasks.TryRemove(t, out _), TaskScheduler.Default);
            }
        }
        finally
        {
            ended.Cancel();
            await Task.WhenAll(tasks.Keys).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    internal static void Tune(Socket socket)
    {
        socket.NoDelay = true;
        // Détecte en 20 s environ un PC éteint ou débranché.
        socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
        socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, 10);
        socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval, 2);
        socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveRetryCount, 5);
    }

    internal static void RequireModernTls(SslStream tls)
    {
        if (tls.SslProtocol is not (SslProtocols.Tls12 or SslProtocols.Tls13)) throw new AuthenticationException();
    }
}
