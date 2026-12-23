using System.Text.Json.Serialization;

namespace WattSmith.Ftms.Codec;

// Fitness Machine Status (0x2ADA), FTMS v1.0 section 4.17. Serialized with a
// "type" field, as the TypeScript codec it was ported from tags its union.
[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(Reset), "reset")]
[JsonDerivedType(typeof(StoppedOrPausedByUser), "stoppedOrPausedByUser")]
[JsonDerivedType(typeof(StoppedBySafetyKey), "stoppedBySafetyKey")]
[JsonDerivedType(typeof(StartedOrResumedByUser), "startedOrResumedByUser")]
[JsonDerivedType(typeof(TargetResistanceChanged), "targetResistanceChanged")]
[JsonDerivedType(typeof(TargetPowerChanged), "targetPowerChanged")]
[JsonDerivedType(typeof(IndoorBikeSimulationChanged), "indoorBikeSimulationChanged")]
[JsonDerivedType(typeof(SpinDownStatus), "spinDownStatus")]
[JsonDerivedType(typeof(ControlPermissionLost), "controlPermissionLost")]
[JsonDerivedType(typeof(Other), "other")]
public abstract record FitnessMachineStatus
{
    private FitnessMachineStatus()
    {
    }

    public sealed record Reset : FitnessMachineStatus;

    public sealed record StoppedOrPausedByUser(StopOrPauseAction Action) : FitnessMachineStatus;

    public sealed record StoppedBySafetyKey : FitnessMachineStatus;

    public sealed record StartedOrResumedByUser : FitnessMachineStatus;

    public sealed record TargetResistanceChanged(double Level) : FitnessMachineStatus;

    public sealed record TargetPowerChanged(int Watts) : FitnessMachineStatus;

    public sealed record IndoorBikeSimulationChanged(IndoorBikeSimulation Simulation) : FitnessMachineStatus;

    public sealed record SpinDownStatus(int Status) : FitnessMachineStatus;

    public sealed record ControlPermissionLost : FitnessMachineStatus;

    public sealed record Other(int OpCode, IReadOnlyList<int> Parameter) : FitnessMachineStatus;

    public static FitnessMachineStatus Decode(ReadOnlySpan<byte> value)
    {
        var r = new ByteReader(value, "Fitness Machine Status");
        var opCode = r.UInt8("Op Code");
        switch (opCode)
        {
            case 0x01:
                return new Reset();
            case 0x02:
                return new StoppedOrPausedByUser(r.UInt8("Control Information") switch
                {
                    0x01 => StopOrPauseAction.Stop,
                    0x02 => StopOrPauseAction.Pause,
                    _ => StopOrPauseAction.Unknown,
                });
            case 0x03:
                return new StoppedBySafetyKey();
            case 0x04:
                return new StartedOrResumedByUser();
            case 0x07:
                // UINT8 at 0.1 resolution, as FTMS v1.0 Table 4.26 defines it and the
                // TypeScript codec it was ported from reads it. Bytes after the parameter are ignored.
                return new TargetResistanceChanged(r.UInt8("New Target Resistance Level") / 10.0);
            case 0x08:
                return new TargetPowerChanged(r.SInt16("New Target Power"));
            case 0x12:
                var wind = r.SInt16("Wind Speed") / 1000.0;
                var grade = r.SInt16("Grade") / 100.0;
                var crr = r.UInt8("Crr") / 10000.0;
                var cw = r.UInt8("Cw") / 100.0;
                return new IndoorBikeSimulationChanged(new IndoorBikeSimulation(wind, grade, crr, cw));
            case 0x14:
                return new SpinDownStatus(r.UInt8("Spin Down Status"));
            case 0xFF:
                return new ControlPermissionLost();
            default:
                var parameter = new List<int>();
                while (r.Remaining > 0) parameter.Add(r.UInt8("Parameter"));
                return new Other(opCode, parameter);
        }
    }
}
