using System.Net;
using EvenVoiceBridge.Core;

namespace EvenVoiceBridge.Core.Tests;

public sealed class NetworkPolicyTests
{
    [Fact]
    public void Lan_is_disabled_by_default_and_only_loopback_is_selected()
    {
        var decision = new WindowsPrivateNetworkBindingPolicy().Resolve(false, false);

        Assert.Equal([IPAddress.Loopback], decision.Addresses);
        Assert.False(decision.HasPrivateLanAddress);
        Assert.Null(decision.BlockReason);
    }

    [Fact]
    public void Lan_requires_explicit_firewall_notice_confirmation()
    {
        var decision = new WindowsPrivateNetworkBindingPolicy().Resolve(true, false);

        Assert.Equal([IPAddress.Loopback], decision.Addresses);
        Assert.Equal("FIREWALL_CONFIRMATION_REQUIRED", decision.BlockReason);
    }

    [Fact]
    public void Private_adapter_filter_excludes_public_and_domain_profiles()
    {
        var privateId = Guid.NewGuid();
        var profiles = new[]
        {
            new WindowsPrivateNetworkBindingPolicy.NetworkAdapterProfile(
                Guid.NewGuid(),
                WindowsPrivateNetworkBindingPolicy.NetworkCategory.Public),
            new WindowsPrivateNetworkBindingPolicy.NetworkAdapterProfile(
                privateId,
                WindowsPrivateNetworkBindingPolicy.NetworkCategory.Private),
            new WindowsPrivateNetworkBindingPolicy.NetworkAdapterProfile(
                Guid.NewGuid(),
                WindowsPrivateNetworkBindingPolicy.NetworkCategory.DomainAuthenticated)
        };

        var result = WindowsPrivateNetworkBindingPolicy.SelectPrivateAdapterIds(profiles);

        Assert.Equal([privateId.ToString("D")], result);
    }

    [Fact]
    public void Windows_network_list_manager_is_readable_through_official_clsid()
    {
        if (!OperatingSystem.IsWindows()) return;

        var succeeded = WindowsPrivateNetworkBindingPolicy.TryGetNetworkAdapterProfiles(out var profiles);

        Assert.True(succeeded);
        Assert.All(profiles, profile => Assert.NotEqual(Guid.Empty, profile.AdapterId));
    }
}
