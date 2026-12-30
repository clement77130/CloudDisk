using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;

namespace CloudDisk.Core;

/// <summary>
/// Recherche d'un PC sur le réseau local, par diffusion UDP. Les réponses ne sont pas fiables :
/// c'est la connexion TLS qui vérifie ensuite l'identité du PC.
/// </summary>
public static class Discovery
{
    public const int Port = 47820;
    const string Magic = "CloudDisk-1";

    sealed record Query(string Magic, string Wanted);
    sealed record Answer(string Magic, string Wanted, int Port);

    /// <summary>Répond aux recherches tant que <paramref name="ct"/> n'est pas annulé.</summary>
    public static async Task AnswerAsync(Socket socket, Func<string, bool> isMe, int tcpPort, CancellationToken ct)
    {
        var buffer = new byte[512];
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var received = await socket.ReceiveFromAsync(buffer, new IPEndPoint(IPAddress.Any, 0), ct);
                var from = (IPEndPoint)received.RemoteEndPoint;
                if (!IsLocal(from.Address)) continue;
                var query = JsonSerializer.Deserialize<Query>(buffer.AsSpan(0, received.ReceivedBytes));
                if (query is { Magic: Magic, Wanted: not null } && isMe(query.Wanted))
                    await socket.SendToAsync(JsonSerializer.SerializeToUtf8Bytes(new Answer(Magic, query.Wanted, tcpPort)), from, ct);
            }
            catch (OperationCanceledException) { return; }
            catch (ObjectDisposedException) { return; }
            catch (JsonException) { }
            catch (SocketException) { await Task.Delay(100, CancellationToken.None); }
        }
    }

    public static Socket Listen(IPAddress address)
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        // Plusieurs sessions Windows peuvent partager en même temps sur un même PC.
        socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        socket.Bind(new IPEndPoint(address, Port));
        return socket;
    }

    /// <summary>Cherche un PC par le début de son code ou par son empreinte. Renvoie toutes les réponses reçues, la liaison la plus rapide d'abord.</summary>
    public static async Task<List<IPEndPoint>> FindAsync(string wanted, CancellationToken ct)
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp) { EnableBroadcast = true };
        socket.Bind(new IPEndPoint(IPAddress.Any, 0));
        var query = JsonSerializer.SerializeToUtf8Bytes(new Query(Magic, wanted));
        var found = new List<IPEndPoint>();
        var buffer = new byte[512];

        for (var attempt = 0; attempt < 3 && found.Count == 0; attempt++)
        {
            foreach (var target in Targets())
                try { await socket.SendToAsync(query, new IPEndPoint(target, Port), ct); }
                catch (SocketException) { /* Carte réseau sans diffusion possible. */ }

            using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
            wait.CancelAfter(1000);
            while (true)
            {
                try
                {
                    var received = await socket.ReceiveFromAsync(buffer, new IPEndPoint(IPAddress.Any, 0), wait.Token);
                    var answer = JsonSerializer.Deserialize<Answer>(buffer.AsSpan(0, received.ReceivedBytes));
                    if (answer is not { Magic: Magic, Port: > 0 and < 65536 } || answer.Wanted != wanted) continue;
                    var host = new IPEndPoint(((IPEndPoint)received.RemoteEndPoint).Address, answer.Port);
                    if (found.Contains(host)) continue;
                    found.Add(host);
                    wait.CancelAfter(250); // Un PC a répondu : on laisse peu de temps aux autres.
                }
                catch (OperationCanceledException) { ct.ThrowIfCancellationRequested(); break; }
                catch (JsonException) { }
                catch (SocketException) { /* Port fermé signalé par un destinataire. */ }
            }
        }
        return FastestFirst(found, Links());
    }

    /// <summary>Câble avant Wi-Fi, même si le Wi-Fi annonce plus : son débit réel est environ la moitié du débit affiché.</summary>
    public static List<IPEndPoint> FastestFirst(List<IPEndPoint> hosts, List<Link> links) => hosts
        .OrderBy(h => links.FirstOrDefault(l => l.Reaches(h.Address)) is { } link ? (link.Wireless ? 1 : 0) : 2)
        .ThenByDescending(h => links.FirstOrDefault(l => l.Reaches(h.Address))?.Speed ?? 0).ToList();

    static IEnumerable<IPAddress> Targets()
    {
        yield return IPAddress.Loopback;
        yield return IPAddress.Broadcast;
        foreach (var link in Links())
        {
            var a = link.Address.GetAddressBytes();
            var m = link.Mask.GetAddressBytes();
            yield return new IPAddress(a.Select((b, i) => (byte)(b | ~m[i])).ToArray());
        }
    }

    /// <summary>Une adresse de ce PC. Sans passerelle : un câble branché directement entre deux PC, ou une carte virtuelle.</summary>
    public sealed record Link(IPAddress Address, IPAddress Mask, bool HasGateway, bool Wireless, long Speed)
    {
        public bool Reaches(IPAddress other)
        {
            byte[] a = Address.GetAddressBytes(), m = Mask.GetAddressBytes(), b = other.MapToIPv4().GetAddressBytes();
            return !a.Where((x, i) => (x & m[i]) != (b[i] & m[i])).Any();
        }
    }

    public static List<Link> Links() =>
        (from n in NetworkInterface.GetAllNetworkInterfaces()
         where n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback
         let ip = n.GetIPProperties()
         from a in ip.UnicastAddresses
         where a.Address.AddressFamily == AddressFamily.InterNetwork
         select new Link(a.Address, a.IPv4Mask, ip.GatewayAddresses.Count > 0, n.NetworkInterfaceType == NetworkInterfaceType.Wireless80211, n.Speed)).ToList();

    /// <summary>Phase 1 : seules les adresses privées sont acceptées, même si la box redirige un port vers ce PC.</summary>
    public static bool IsLocal(IPAddress address)
    {
        if (IPAddress.IsLoopback(address)) return true;
        var b = address.MapToIPv4().GetAddressBytes();
        return b[0] == 10 || (b[0] == 172 && b[1] is >= 16 and < 32) || (b[0] == 192 && b[1] == 168) || (b[0] == 169 && b[1] == 254);
    }
}
