using WattSmith.Ftms.Gatt;

namespace WattSmith.Ftms.Tests;

// Ported from bluetooth.test.ts on the fm/ws-pr4-bluetooth branch; its browser support and device
// picker tests have no desktop counterpart.
public class BluetoothUuidTests
{
    [Fact]
    public void Expands16BitUuidsAndNamesKnownOnes()
    {
        Assert.Equal(Guid.Parse("00001826-0000-1000-8000-00805f9b34fb"), BluetoothUuids.FromShort(0x1826));
        Assert.Equal("indoorBikeData (0x2AD2)", BluetoothUuids.Describe(Guid.Parse("00002AD2-0000-1000-8000-00805f9b34fb")));
        Assert.Equal("0xABCD", BluetoothUuids.Describe(Guid.Parse("0000abcd-0000-1000-8000-00805f9b34fb")));
        Assert.Equal("wahooTrainer (a026e005-0a7d-4ab3-97fa-f1500f9feb8b)", BluetoothUuids.Describe(Characteristics.WahooTrainer));
    }
}
