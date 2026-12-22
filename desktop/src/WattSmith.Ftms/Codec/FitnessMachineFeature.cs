using System.Text.Json.Serialization;

namespace WattSmith.Ftms.Codec;

// Fitness Machine Features field, FTMS v1.0 Table 4.3.
public sealed record MachineFeatures([property: JsonIgnore] uint Raw)
{
    private bool Bit(int n) => ByteReader.Bit(Raw, n);

    public bool AverageSpeed => Bit(0);
    public bool Cadence => Bit(1);
    public bool TotalDistance => Bit(2);
    public bool Inclination => Bit(3);
    public bool ElevationGain => Bit(4);
    public bool Pace => Bit(5);
    public bool StepCount => Bit(6);
    public bool ResistanceLevel => Bit(7);
    public bool StrideCount => Bit(8);
    public bool ExpendedEnergy => Bit(9);
    public bool HeartRateMeasurement => Bit(10);
    public bool MetabolicEquivalent => Bit(11);
    public bool ElapsedTime => Bit(12);
    public bool RemainingTime => Bit(13);
    public bool PowerMeasurement => Bit(14);
    public bool ForceOnBeltAndPowerOutput => Bit(15);
    public bool UserDataRetention => Bit(16);
}

// Target Setting Features field, FTMS v1.0 Table 4.4.
public sealed record TargetSettingFeatures([property: JsonIgnore] uint Raw)
{
    private bool Bit(int n) => ByteReader.Bit(Raw, n);

    public bool Speed => Bit(0);
    public bool Inclination => Bit(1);
    public bool Resistance => Bit(2);
    public bool Power => Bit(3);
    public bool HeartRate => Bit(4);
    public bool TargetedExpendedEnergy => Bit(5);
    public bool TargetedStepNumber => Bit(6);
    public bool TargetedStrideNumber => Bit(7);
    public bool TargetedDistance => Bit(8);
    public bool TargetedTrainingTime => Bit(9);
    public bool TargetedTimeInTwoHeartRateZones => Bit(10);
    public bool TargetedTimeInThreeHeartRateZones => Bit(11);
    public bool TargetedTimeInFiveHeartRateZones => Bit(12);
    public bool IndoorBikeSimulation => Bit(13);
    public bool WheelCircumference => Bit(14);
    public bool SpinDownControl => Bit(15);
    public bool TargetedCadence => Bit(16);
}

// Fitness Machine Feature (0x2ACC), FTMS v1.0 section 4.3.
public sealed record FitnessMachineFeature(uint MachineRaw, uint TargetRaw)
{
    public MachineFeatures Machine => new(MachineRaw);
    public TargetSettingFeatures Target => new(TargetRaw);

    public static FitnessMachineFeature Decode(ReadOnlySpan<byte> value)
    {
        var r = new ByteReader(value, "Fitness Machine Feature");
        var machine = r.UInt32("Fitness Machine Features");
        var target = r.UInt32("Target Setting Features");
        return new FitnessMachineFeature(machine, target);
    }
}

// Supported Power Range (0x2AD8), FTMS v1.0 section 4.14.
public sealed record SupportedPowerRange(int MinWatts, int MaxWatts, int IncrementWatts)
{
    public static SupportedPowerRange Decode(ReadOnlySpan<byte> value)
    {
        var r = new ByteReader(value, "Supported Power Range");
        int min = r.SInt16("Minimum Power");
        int max = r.SInt16("Maximum Power");
        return new SupportedPowerRange(min, max, r.UInt16("Minimum Increment"));
    }
}
