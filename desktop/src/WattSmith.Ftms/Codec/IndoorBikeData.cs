namespace WattSmith.Ftms.Codec;

// Indoor Bike Data (0x2AD2), FTMS v1.0 section 4.9. Fields the flags leave out are null.
public sealed record IndoorBikeData
{
    private const string Name = "Indoor Bike Data";

    // More Data (flags bit 0): this notification is part of a split data record
    // and carries no Instantaneous Speed field.
    public bool MoreData { get; init; }
    public double? SpeedKmh { get; init; }
    public double? AverageSpeedKmh { get; init; }
    public double? CadenceRpm { get; init; }
    public double? AverageCadenceRpm { get; init; }
    public int? TotalDistanceMeters { get; init; }
    public int? ResistanceLevel { get; init; }
    public int? PowerWatts { get; init; }
    public int? AveragePowerWatts { get; init; }
    // Energy fields use the specification's "data not available" sentinels
    // (0xFFFF, 0xFF); those come back as null.
    public int? TotalEnergyKcal { get; init; }
    public int? EnergyPerHourKcal { get; init; }
    public int? EnergyPerMinuteKcal { get; init; }
    public int? HeartRateBpm { get; init; }
    public double? MetabolicEquivalent { get; init; }
    public int? ElapsedSeconds { get; init; }
    public int? RemainingSeconds { get; init; }

    // Resistance Level is sint16 in the characteristic definition published with
    // FTMS v1.0 (and in the open-source parsers written against it, such as
    // pycycling), but uint8 in the current GSS. The two layouts differ by one
    // byte, so the payload length picks the width; v1.0's sint16 wins when
    // neither fits exactly. Bytes after the defined fields are ignored.
    public static IndoorBikeData Decode(ReadOnlySpan<byte> value)
    {
        var flags = new ByteReader(value, Name).UInt16("Flags");
        if (ByteReader.Bit(flags, 5))
        {
            foreach (var width in (ReadOnlySpan<int>)[2, 1])
            {
                try
                {
                    return Read(value, width, exact: true);
                }
                catch (CodecException)
                {
                    // Try the other width.
                }
            }
        }
        return Read(value, 2, exact: false);
    }

    private static IndoorBikeData Read(ReadOnlySpan<byte> value, int resistanceWidth, bool exact)
    {
        var r = new ByteReader(value, Name);
        uint flags = r.UInt16("Flags");
        bool Bit(int n) => ByteReader.Bit(flags, n);
        var data = new IndoorBikeData { MoreData = Bit(0) };

        // Bit 0 is inverted: speed is present when More Data is 0.
        if (!Bit(0)) data = data with { SpeedKmh = r.UInt16("Instantaneous Speed") / 100.0 };
        if (Bit(1)) data = data with { AverageSpeedKmh = r.UInt16("Average Speed") / 100.0 };
        if (Bit(2)) data = data with { CadenceRpm = r.UInt16("Instantaneous Cadence") / 2.0 };
        if (Bit(3)) data = data with { AverageCadenceRpm = r.UInt16("Average Cadence") / 2.0 };
        if (Bit(4)) data = data with { TotalDistanceMeters = r.UInt24("Total Distance") };
        if (Bit(5))
        {
            data = data with
            {
                ResistanceLevel = resistanceWidth == 2 ? r.SInt16("Resistance Level") : r.UInt8("Resistance Level"),
            };
        }
        if (Bit(6)) data = data with { PowerWatts = r.SInt16("Instantaneous Power") };
        if (Bit(7)) data = data with { AveragePowerWatts = r.SInt16("Average Power") };
        if (Bit(8))
        {
            var total = r.UInt16("Total Energy");
            var perHour = r.UInt16("Energy Per Hour");
            var perMinute = r.UInt8("Energy Per Minute");
            data = data with
            {
                TotalEnergyKcal = total == 0xFFFF ? null : total,
                EnergyPerHourKcal = perHour == 0xFFFF ? null : perHour,
                EnergyPerMinuteKcal = perMinute == 0xFF ? null : perMinute,
            };
        }
        if (Bit(9)) data = data with { HeartRateBpm = r.UInt8("Heart Rate") };
        if (Bit(10)) data = data with { MetabolicEquivalent = r.UInt8("Metabolic Equivalent") / 10.0 };
        if (Bit(11)) data = data with { ElapsedSeconds = r.UInt16("Elapsed Time") };
        if (Bit(12)) data = data with { RemainingSeconds = r.UInt16("Remaining Time") };
        if (exact && r.Remaining != 0) throw new CodecException($"{Name}: {r.Remaining} trailing byte(s)");
        return data;
    }
}
