namespace WattSmith.Ftms.Codec;

// Decoder names, as capture files spell them. They are copied from the
// TypeScript codec on the fm/ws-pr4-bluetooth branch, so its capture format is kept.
public static class CharacteristicName
{
    public const string IndoorBikeData = "indoorBikeData";
    public const string CyclingPowerMeasurement = "cyclingPowerMeasurement";
    public const string CyclingPowerFeature = "cyclingPowerFeature";
    public const string HeartRateMeasurement = "heartRateMeasurement";
    public const string FitnessMachineFeature = "fitnessMachineFeature";
    public const string SupportedPowerRange = "supportedPowerRange";
    public const string ControlPointResponse = "controlPointResponse";
    public const string FitnessMachineStatus = "fitnessMachineStatus";
}

public static class CharacteristicDecoders
{
    public static IReadOnlyList<string> Names { get; } =
    [
        CharacteristicName.IndoorBikeData,
        CharacteristicName.CyclingPowerMeasurement,
        CharacteristicName.CyclingPowerFeature,
        CharacteristicName.HeartRateMeasurement,
        CharacteristicName.FitnessMachineFeature,
        CharacteristicName.SupportedPowerRange,
        CharacteristicName.ControlPointResponse,
        CharacteristicName.FitnessMachineStatus,
    ];

    public static bool IsDecodable(string? name) => name is not null && Names.Contains(name);

    // Decodes a value by its characteristic name. Throws CodecException when the
    // bytes do not fit, ArgumentException for a name without a decoder.
    public static object Decode(string name, ReadOnlySpan<byte> value) => name switch
    {
        CharacteristicName.IndoorBikeData => IndoorBikeData.Decode(value),
        CharacteristicName.CyclingPowerMeasurement => CyclingPowerMeasurement.Decode(value),
        CharacteristicName.CyclingPowerFeature => CyclingPowerFeature.Decode(value),
        CharacteristicName.HeartRateMeasurement => HeartRateMeasurement.Decode(value),
        CharacteristicName.FitnessMachineFeature => FitnessMachineFeature.Decode(value),
        CharacteristicName.SupportedPowerRange => SupportedPowerRange.Decode(value),
        CharacteristicName.ControlPointResponse => ControlPointResponse.Decode(value),
        CharacteristicName.FitnessMachineStatus => FitnessMachineStatus.Decode(value),
        _ => throw new ArgumentException($"No decoder for characteristic \"{name}\".", nameof(name)),
    };
}
