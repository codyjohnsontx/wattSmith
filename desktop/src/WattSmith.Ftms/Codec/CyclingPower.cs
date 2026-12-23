namespace WattSmith.Ftms.Codec;

public sealed record WheelRevolutionData(
    long CumulativeRevolutions,
    // Unit 1/2048 s, rolls over at 65536.
    int LastEventTime2048);

public sealed record CrankRevolutionData(
    // Rolls over at 65536.
    int CumulativeRevolutions,
    // Unit 1/1024 s, rolls over at 65536.
    int LastEventTime1024)
{
    // Cadence from two consecutive crank revolution readings, handling the uint16
    // rollover of both counters. Returns null when no new crank event happened
    // between the readings (the event time did not move), which is how a sensor
    // reports "no new revolution yet"; the caller decides when that means 0 rpm.
    public static double? CadenceRpm(CrankRevolutionData previous, CrankRevolutionData next)
    {
        var revolutions = (next.CumulativeRevolutions - previous.CumulativeRevolutions + 0x10000) % 0x10000;
        var ticks = (next.LastEventTime1024 - previous.LastEventTime1024 + 0x10000) % 0x10000;
        if (ticks == 0) return null;
        return revolutions * 60.0 * 1024 / ticks;
    }
}

// Cycling Power Measurement (0x2A63), from the GSS.
public sealed record CyclingPowerMeasurement
{
    private const string Name = "Cycling Power Measurement";

    public int PowerWatts { get; init; }
    // Percent, resolution 0.5.
    public double? PedalPowerBalancePercent { get; init; }
    public double? AccumulatedTorqueNm { get; init; }
    public WheelRevolutionData? Wheel { get; init; }
    public CrankRevolutionData? Crank { get; init; }
    public int? AccumulatedEnergyKj { get; init; }

    public static CyclingPowerMeasurement Decode(ReadOnlySpan<byte> value)
    {
        var r = new ByteReader(value, Name);
        uint flags = r.UInt16("Flags");
        bool Bit(int n) => ByteReader.Bit(flags, n);
        var data = new CyclingPowerMeasurement { PowerWatts = r.SInt16("Instantaneous Power") };

        if (Bit(0)) data = data with { PedalPowerBalancePercent = r.UInt8("Pedal Power Balance") / 2.0 };
        if (Bit(2)) data = data with { AccumulatedTorqueNm = r.UInt16("Accumulated Torque") / 32.0 };
        if (Bit(4))
        {
            var revolutions = r.UInt32("Cumulative Wheel Revolutions");
            data = data with { Wheel = new WheelRevolutionData(revolutions, r.UInt16("Last Wheel Event Time")) };
        }
        if (Bit(5))
        {
            var revolutions = r.UInt16("Cumulative Crank Revolutions");
            data = data with { Crank = new CrankRevolutionData(revolutions, r.UInt16("Last Crank Event Time")) };
        }
        // The remaining fields are skipped only to reach Accumulated Energy.
        if (Bit(6)) r.Skip(4, "Extreme Force Magnitudes");
        if (Bit(7)) r.Skip(4, "Extreme Torque Magnitudes");
        if (Bit(8)) r.Skip(3, "Extreme Angles");
        if (Bit(9)) r.Skip(2, "Top Dead Spot Angle");
        if (Bit(10)) r.Skip(2, "Bottom Dead Spot Angle");
        if (Bit(11)) data = data with { AccumulatedEnergyKj = r.UInt16("Accumulated Energy") };
        return data;
    }
}

// Cycling Power Feature (0x2A65), from the GSS.
public sealed record CyclingPowerFeature(
    uint Raw,
    // Octets the device sent; the specification defines 4.
    int Octets,
    bool WheelRevolutionData,
    bool CrankRevolutionData)
{
    private const string Name = "Cycling Power Feature";

    // The field is 32 bits, but a KICKR CORE on firmware 1.5.36 sends only 2. A
    // short value is accepted and the bytes it leaves out read as 0, which keeps
    // the low bits (wheel and crank revolution data) usable.
    public static CyclingPowerFeature Decode(ReadOnlySpan<byte> value)
    {
        var r = new ByteReader(value, Name);
        var octets = Math.Min(value.Length, 4);
        if (octets < 2) r.UInt16(Name);
        uint raw = 0;
        for (var i = 0; i < octets; i++) raw |= (uint)r.UInt8(Name) << (8 * i);
        return new CyclingPowerFeature(raw, octets, ByteReader.Bit(raw, 2), ByteReader.Bit(raw, 3));
    }
}
