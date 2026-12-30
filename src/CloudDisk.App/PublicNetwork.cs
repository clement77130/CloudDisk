using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace CloudDisk.App;

/// <summary>Sur un réseau « public », le pare-feu de Windows bloque les PC qui veulent se connecter à celui-ci.</summary>
static class PublicNetwork
{
    /// <summary>Nom du réseau public utilisé par ce PC, ou null. Seuls le Wi-Fi et le câble reliés à une box comptent : ni VPN, ni carte virtuelle isolée.</summary>
    public static string? Find()
    {
        try
        {
            var used = NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType is NetworkInterfaceType.Wireless80211 or NetworkInterfaceType.Ethernet
                    && n.GetIPProperties().GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork))
                .Select(n => Guid.Parse(n.Id)).ToHashSet();
            dynamic manager = Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("DCB00C01-570F-4A9B-8D69-199FDBA5723B"))!)!;
            foreach (var item in manager.GetNetworkConnections())
            {
                var connection = (INetworkConnection)item;
                if (!used.Contains(connection.GetAdapterId())) continue;
                dynamic network = connection.GetNetwork();
                if ((int)network.GetCategory() == 0) return (string)network.GetName();
            }
        }
        // Service réseau de Windows arrêté : pas d'alerte, le partage fonctionne comme avant.
        catch (Exception e) when (e is COMException or InvalidCastException or NetworkInformationException) { }
        return null;
    }

    /// <summary>Interface de Windows (netlistmgr.h). L'ordre des méthodes compte.</summary>
    [ComImport, Guid("DCB00005-570F-4A9B-8D69-199FDBA5723B"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
    interface INetworkConnection
    {
        [return: MarshalAs(UnmanagedType.IDispatch)] object GetNetwork();
        bool IsConnectedToInternet { get; }
        bool IsConnected { get; }
        int GetConnectivity();
        Guid GetConnectionId();
        Guid GetAdapterId();
    }
}