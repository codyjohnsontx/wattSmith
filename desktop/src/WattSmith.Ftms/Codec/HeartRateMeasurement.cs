namespace WattSmith.Ftms.Codec;

// Heart Rate Measurement (0x2A37), from the GSS.
public sealed record HeartRateMeasurement
{
    private const string Name = "Heart Rate Measurement";

    public int HeartRateBpm { get; init; }
    // Null when the strap does not support contact detection.
    public bool? SensorContact { get; init; }
    public int? EnergyExpended { get; init; }
    // Oldest first, in milliseconds (the wire unit is 1/1024 s).
    public IReadOnlyList<double> RrIntervalsMs { get; init; } = [];

    public static HeartRateMeasurement Decode(ReadOnlySpan<byte> value)
    {
        var r = new ByteReader(value, Name);
        uint flags = r.UInt8("Flags");
        bool Bit(int n) => ByteReader.Bit(flags, n);
        int heartRate = Bit(0) ? r.UInt16("Heart Rate (uint16)") : r.UInt8("Heart Rate (uint8)");
        var data = new HeartRateMeasurement { HeartRateBpm = heartRate };
        if (Bit(2)) data = data with { SensorContact = Bit(1) };
        if (Bit(3)) data = data with { EnergyExpended = r.UInt16("Energy Expended") };
        if (Bit(4))
        {
            if (r.Remaining % 2 != 0) throw new CodecException($"{Name}: odd RR-Interval byte count");
            var intervals = new List<double>();
            while (r.Remaining > 0) intervals.Add(r.UInt16("RR-Interval") * 1000.0 / 1024);
            data = data with { RrIntervalsMs = intervals };
        }
        return data;
    }
}
