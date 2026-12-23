using System.Text.Json.Nodes;
using WattSmith.Ftms.Capture;
using WattSmith.Ftms.Codec;

namespace WattSmith.Ftms.Tests;

// Ported from codec.test.ts in the TypeScript codec on the fm/ws-pr4-bluetooth branch (closed
// pull request 20, not on main). The vectors in fixtures/spec-vectors.json were
// copied unchanged from that branch, so this port is held to the bytes its tests expected.
public class SpecByteVectorTests
{
    private static readonly JsonObject Vectors = Fixtures.Read("spec-vectors.json");

    private static JsonObject Vector(string list, string name) =>
        Vectors[list]!.AsArray().Select(v => v!.AsObject()).Single(v => (string)v["name"]! == name);

    public static TheoryData<string> DecodeVectors() => [.. Vectors["decode"]!.AsArray().Select(v => (string)v!["name"]!)];

    public static TheoryData<string> EncodeVectors() => [.. Vectors["encode"]!.AsArray().Select(v => (string)v!["name"]!)];

    private static readonly Dictionary<string, Func<JsonArray, byte[]>> Encoders = new()
    {
        ["requestControl"] = _ => ControlPointCommands.RequestControl(),
        ["reset"] = _ => ControlPointCommands.Reset(),
        ["startOrResume"] = _ => ControlPointCommands.StartOrResume(),
        ["stopOrPause"] = args => ControlPointCommands.StopOrPause(
            (string)args[0]! == "stop" ? StopOrPauseAction.Stop : StopOrPauseAction.Pause),
        ["setTargetPower"] = args => ControlPointCommands.SetTargetPower((double)args[0]!),
        ["setIndoorBikeSimulation"] = args => ControlPointCommands.SetIndoorBikeSimulation(new IndoorBikeSimulation(
            (double)args[0]!["windSpeedMps"]!,
            (double)args[0]!["gradePercent"]!,
            (double)args[0]!["crr"]!,
            (double)args[0]!["cw"]!)),
        ["wahooUnlock"] = _ => WahooCommands.EncodeUnlock(),
        ["wahooSetErg"] = args => WahooCommands.EncodeSetErg((double)args[0]!),
    };

    [Fact]
    public void TheFixtureHolds58Vectors()
    {
        Assert.Equal(43, Vectors["decode"]!.AsArray().Count);
        Assert.Equal(15, Vectors["encode"]!.AsArray().Count);
    }

    [Theory]
    [MemberData(nameof(DecodeVectors))]
    public void Decodes(string name)
    {
        var vector = Vector("decode", name);
        var characteristic = (string)vector["characteristic"]!;
        var bytes = Hex.FromHex((string)vector["hex"]!);
        if (vector["error"] is not null && (bool)vector["error"]!)
        {
            Assert.Throws<CodecException>(() => CharacteristicDecoders.Decode(characteristic, bytes));
        }
        else
        {
            Fixtures.AssertJsonEqual(vector["expected"], Fixtures.ToJson(CharacteristicDecoders.Decode(characteristic, bytes)));
        }
    }

    [Theory]
    [MemberData(nameof(EncodeVectors))]
    public void Encodes(string name)
    {
        var vector = Vector("encode", name);
        var encode = Encoders[(string)vector["encoder"]!];
        Assert.Equal((string)vector["hex"]!, Hex.ToHex(encode(vector["args"]!.AsArray())));
    }
}

// Real notifications recorded with the byte capture are committed unchanged as
// fixtures/kickr-core-<firmware>.json. Every recorded payload must decode, and
// trainer power must be plausible. Skipped until one is recorded on a KICKR CORE.
public class RecordedHardwareCaptureTests
{
    [Fact]
    public void DecodesEveryNotificationInEachCommittedCapture()
    {
        var captures = Directory.EnumerateFiles(Fixtures.Directory)
            .Where(path => CaptureFile.FileNamePattern.IsMatch(Path.GetFileName(path)))
            .Order(StringComparer.Ordinal)
            .ToList();
        if (captures.Count == 0) Assert.Skip("No capture recorded on a KICKR CORE yet.");

        foreach (var path in captures)
        {
            var capture = CaptureFile.Parse(File.ReadAllText(path));
            foreach (var notification in capture.Notifications)
            {
                var decoded = Fixtures.ToJson(
                    CharacteristicDecoders.Decode(notification.Characteristic, Hex.FromHex(notification.Hex)));
                if (decoded["powerWatts"] is { } power)
                {
                    var watts = power.GetValue<double>();
                    Assert.True(watts is >= 0 and < 2500, $"{Path.GetFileName(path)}: {notification.Hex} decodes to {watts} W");
                }
            }
        }
    }
}

public class CrankCadenceTests
{
    [Fact]
    public void DerivesCadenceFromRevolutionsOver1024thSecondTicks()
    {
        var rpm = CrankRevolutionData.CadenceRpm(new(500, 51200), new(501, 51883));
        Assert.Equal(89.96, rpm!.Value, 2);
    }

    [Fact]
    public void HandlesRolloverOfBothCounters()
    {
        var rpm = CrankRevolutionData.CadenceRpm(new(65535, 65000), new(1, 829));
        Assert.Equal(90.02, rpm!.Value, 2);
    }

    [Fact]
    public void ReturnsNullWhenNoNewCrankEventArrived()
    {
        var reading = new CrankRevolutionData(10, 2048);
        Assert.Null(CrankRevolutionData.CadenceRpm(reading, reading));
    }
}

public class HexTests
{
    [Fact]
    public void RoundTripsAndAcceptsSeparators()
    {
        Assert.Equal("0a 0b ff 00", Hex.ToHex(Hex.FromHex("0A:0b-FF 00")));
    }

    [Fact]
    public void RejectsMalformedHex()
    {
        Assert.Throws<CodecException>(() => Hex.FromHex("abc"));
        Assert.Throws<CodecException>(() => Hex.FromHex("zz"));
    }
}

public class IndoorBikeDataTests
{
    [Fact]
    public void IgnoresBytesAVendorAppendsAfterTheDefinedFields()
    {
        Assert.Equal(
            new IndoorBikeData { MoreData = false, SpeedKmh = 30, CadenceRpm = 90, PowerWatts = 150 },
            IndoorBikeData.Decode(Hex.FromHex("44 00 b8 0b b4 00 96 00 aa")));
    }

    [Fact]
    public void NamesTheMissingFieldWhenANotificationIsTruncated()
    {
        var error = Assert.Throws<CodecException>(() => IndoorBikeData.Decode(Hex.FromHex("44 00 b8 0b b4")));
        Assert.Contains("Instantaneous Cadence", error.Message);
    }
}

public class CyclingPowerFeatureTests
{
    // A KICKR CORE on firmware 1.5.36 sends this field as 2 bytes. Its real bytes
    // were not recorded, so this is a synthetic 2-byte value (wheel and crank
    // revolution data bits set) that exercises the short-length path.
    [Fact]
    public void AcceptsAShortValueAndReadsTheMissingBytesAsZero()
    {
        var feature = CyclingPowerFeature.Decode(Hex.FromHex("0c 00"));
        Assert.Equal(new CyclingPowerFeature(Raw: 12, Octets: 2, WheelRevolutionData: true, CrankRevolutionData: true), feature);
    }
}
