using EvenVoiceBridge.Windows;

namespace EvenVoiceBridge.Core.Tests;

public sealed class SingleInstanceCoordinatorTests
{
    [Fact]
    public void Second_instance_signals_primary_instead_of_becoming_primary()
    {
        var instanceName = $"EvenVoiceBridge.Test.{Guid.NewGuid():N}";
        using var activated = new ManualResetEventSlim();
        using var primary = SingleInstanceCoordinator.Acquire(activated.Set, instanceName);
        Assert.True(primary.IsPrimary);

        using var secondary = SingleInstanceCoordinator.Acquire(() => { }, instanceName);

        Assert.False(secondary.IsPrimary);
        Assert.True(activated.Wait(TimeSpan.FromSeconds(2)));
    }
}
