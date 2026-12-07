using System.Collections;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace EvenVoiceBridge.Core;

public sealed record NetworkBindingDecision(
    IReadOnlyList<IPAddress> Addresses,
    bool HasPrivateLanAddress,
    string? BlockReason);

public interface INetworkBindingPolicy
{
    NetworkBindingDecision Resolve(bool allowLanConnections, bool firewallNoticeConfirmed);
}

public sealed class WindowsPrivateNetworkBindingPolicy : INetworkBindingPolicy
{
    private static readonly Guid NetworkListManagerClassId = new("DCB00C01-570F-4A9B-8D69-199FDBA5723B");

    public NetworkBindingDecision Resolve(bool allowLanConnections, bool firewallNoticeConfirmed)
    {
        if (!allowLanConnections)
        {
            return new NetworkBindingDecision([IPAddress.Loopback], false, null);
        }

        if (!firewallNoticeConfirmed)
        {
            return new NetworkBindingDecision([IPAddress.Loopback], false, "FIREWALL_CONFIRMATION_REQUIRED");
        }

        var privateAddresses = ResolvePrivateAddresses();
        return privateAddresses.Count == 0
            ? new NetworkBindingDecision([IPAddress.Loopback], false, "PRIVATE_NETWORK_REQUIRED")
            : new NetworkBindingDecision([IPAddress.Loopback, .. privateAddresses], true, null);
    }

    private static IReadOnlyList<IPAddress> ResolvePrivateAddresses()
    {
        var privateAdapterIds = GetPrivateAdapterIds();
        if (privateAdapterIds.Count == 0) return [];

        return NetworkInterface.GetAllNetworkInterfaces()
            .Where(adapter => privateAdapterIds.Contains(NormalizeAdapterId(adapter.Id)) && adapter.OperationalStatus == OperationalStatus.Up)
            .SelectMany(adapter => adapter.GetIPProperties().UnicastAddresses)
            .Select(address => address.Address)
            .Where(IsUsablePrivateIpv4)
            .Distinct()
            .OrderBy(address => address.ToString(), StringComparer.Ordinal)
            .ToArray();
    }

    private static HashSet<string> GetPrivateAdapterIds()
    {
        if (!TryGetNetworkAdapterProfiles(out var profiles))
        {
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }

        return SelectPrivateAdapterIds(profiles);
    }

    internal static HashSet<string> SelectPrivateAdapterIds(IEnumerable<NetworkAdapterProfile> profiles) =>
        profiles
            .Where(profile => profile.Category == NetworkCategory.Private)
            .Select(profile => NormalizeAdapterId(profile.AdapterId.ToString("D")))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    internal static bool TryGetNetworkAdapterProfiles(out IReadOnlyList<NetworkAdapterProfile> profiles)
    {
        profiles = [];
        if (!OperatingSystem.IsWindows()) return false;

        try
        {
            // The Network List Manager coclass is officially identified by CLSID.
            // Some Windows installations do not register the legacy "NetworkListManager"
            // ProgID, so resolving only that name incorrectly reports no Private network.
            var managerType = Type.GetTypeFromCLSID(NetworkListManagerClassId);
            if (managerType is null) return false;

            var manager = (INetworkListManagerInterop)Activator.CreateInstance(managerType)!;
            var result = new List<NetworkAdapterProfile>();
            foreach (var item in (IEnumerable)manager.GetNetworkConnections())
            {
                var connection = (INetworkConnectionInterop)item;
                var network = (INetworkInterop)connection.GetNetwork();
                result.Add(new NetworkAdapterProfile(connection.GetAdapterId(), network.GetCategory()));
            }

            profiles = result;
            return true;
        }
        catch (Exception)
        {
            profiles = [];
            return false;
        }
    }

    private static string NormalizeAdapterId(string value) => value.Trim('{', '}');

    internal static bool IsUsablePrivateIpv4(IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork || IPAddress.IsLoopback(address)) return false;
        var bytes = address.GetAddressBytes();
        return bytes[0] == 10 ||
               (bytes[0] == 172 && bytes[1] is >= 16 and <= 31) ||
               (bytes[0] == 192 && bytes[1] == 168);
    }

    internal readonly record struct NetworkAdapterProfile(Guid AdapterId, NetworkCategory Category);

    internal enum NetworkCategory
    {
        Public = 0,
        Private = 1,
        DomainAuthenticated = 2
    }

    [ComImport]
    [Guid("DCB00000-570F-4A9B-8D69-199FDBA5723B")]
    [InterfaceType(ComInterfaceType.InterfaceIsDual)]
    private interface INetworkListManagerInterop
    {
        [return: MarshalAs(UnmanagedType.Interface)]
        object GetNetworks(int flags);

        [return: MarshalAs(UnmanagedType.Interface)]
        object GetNetwork(Guid networkId);

        [return: MarshalAs(UnmanagedType.Interface)]
        object GetNetworkConnections();

        [return: MarshalAs(UnmanagedType.Interface)]
        object GetNetworkConnection(Guid networkConnectionId);

        bool IsConnectedToInternet { get; }

        bool IsConnected { get; }

        int GetConnectivity();
    }

    [ComImport]
    [Guid("DCB00005-570F-4A9B-8D69-199FDBA5723B")]
    [InterfaceType(ComInterfaceType.InterfaceIsDual)]
    private interface INetworkConnectionInterop
    {
        [return: MarshalAs(UnmanagedType.Interface)]
        object GetNetwork();

        bool IsConnectedToInternet { get; }

        bool IsConnected { get; }

        int GetConnectivity();

        Guid GetConnectionId();

        Guid GetAdapterId();

        int GetDomainType();
    }

    [ComImport]
    [Guid("DCB00002-570F-4A9B-8D69-199FDBA5723B")]
    [InterfaceType(ComInterfaceType.InterfaceIsDual)]
    private interface INetworkInterop
    {
        [return: MarshalAs(UnmanagedType.BStr)]
        string GetName();

        void SetName([MarshalAs(UnmanagedType.BStr)] string name);

        [return: MarshalAs(UnmanagedType.BStr)]
        string GetDescription();

        void SetDescription([MarshalAs(UnmanagedType.BStr)] string description);

        Guid GetNetworkId();

        int GetDomainType();

        [return: MarshalAs(UnmanagedType.Interface)]
        object GetNetworkConnections();

        void GetTimeCreatedAndConnected(
            out uint lowTimeCreated,
            out uint highTimeCreated,
            out uint lowTimeConnected,
            out uint highTimeConnected);

        bool IsConnectedToInternet { get; }

        bool IsConnected { get; }

        int GetConnectivity();

        NetworkCategory GetCategory();

        void SetCategory(NetworkCategory category);
    }
}
