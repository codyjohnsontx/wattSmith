using System.Text.Json.Nodes;
using WattSmith.Ftms.Codec;

namespace WattSmith.Ftms.Tests;

// Bytes from a real KICKR CORE (fixtures/hardware-run-1.json).
public class HardwareBytesTests
{
    private static readonly JsonObject Run1 = Fixtures.Read("hardware-run-1.json");

    public static TheoryData<string> Run1Notifications() =>
        [.. Run1["notifications"]!.AsArray().Select(n => (string)n!["name"]!)];

    [Theory]
    [MemberData(nameof(Run1Notifications))]
    public void DecodesBytesFromRun1(string name)
    {
        var notification = Run1["notifications"]!.AsArray().Single(n => (string)n!["name"]! == name)!;
        var decoded = CharacteristicDecoders.Decode(
            (string)notification["characteristic"]!,
            Hex.FromHex((string)notification["hex"]!));
        Fixtures.AssertJsonEqual(notification["expected"], Fixtures.ToJson(decoded));
    }

    [Fact]
    public void AcceptsATwoByteCyclingPowerFeatureLikeTheKickrCoreSends()
    {
        var feature = CyclingPowerFeature.Decode(Hex.FromHex("0c 00"));
        Assert.Equal(2, feature.Octets);
        Assert.True(feature.CrankRevolutionData);
    }
}
