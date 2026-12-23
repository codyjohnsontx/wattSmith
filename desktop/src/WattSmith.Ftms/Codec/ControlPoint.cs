using System.Globalization;

namespace WattSmith.Ftms.Codec;

// Fitness Machine Control Point (0x2AD9), FTMS v1.0 section 4.16.
public static class ControlOpCode
{
    public const byte RequestControl = 0x00;
    public const byte Reset = 0x01;
    public const byte SetTargetResistanceLevel = 0x04;
    public const byte SetTargetPower = 0x05;
    public const byte StartOrResume = 0x07;
    public const byte StopOrPause = 0x08;
    public const byte SetIndoorBikeSimulation = 0x11;
    public const byte ResponseCode = 0x80;

    public static IReadOnlyDictionary<byte, string> Names { get; } = new Dictionary<byte, string>
    {
        [0x00] = "Request Control",
        [0x01] = "Reset",
        [0x02] = "Set Target Speed",
        [0x03] = "Set Target Inclination",
        [0x04] = "Set Target Resistance Level",
        [0x05] = "Set Target Power",
        [0x06] = "Set Target Heart Rate",
        [0x07] = "Start or Resume",
        [0x08] = "Stop or Pause",
        [0x11] = "Set Indoor Bike Simulation Parameters",
        [0x12] = "Set Wheel Circumference",
        [0x13] = "Spin Down Control",
        [0x14] = "Set Targeted Cadence",
    };
}

// Result codes, FTMS v1.0 Table 4.24.
public static class ControlResultCode
{
    public const byte Success = 0x01;
    public const byte OpCodeNotSupported = 0x02;
    public const byte InvalidParameter = 0x03;
    public const byte OperationFailed = 0x04;
    public const byte ControlNotPermitted = 0x05;
}

public enum ControlResult
{
    Success,
    OpCodeNotSupported,
    InvalidParameter,
    OperationFailed,
    ControlNotPermitted,
    Unknown,
}

// Control Information: 0x01 stop, 0x02 pause (FTMS Table 4.16). Unknown appears
// only in a decoded status.
public enum StopOrPauseAction
{
    Stop,
    Pause,
    Unknown,
}

public sealed record IndoorBikeSimulation(
    double WindSpeedMps,
    double GradePercent,
    // Coefficient of rolling resistance, unitless.
    double Crr,
    // Wind resistance coefficient, kg/m.
    double Cw)
{
    // Flat road: what the trainer layer sends to leave ERG for free riding.
    public static IndoorBikeSimulation FlatRoad { get; } = new(0, 0, 0.004, 0.51);
}

public sealed record ControlPointResponse(
    int RequestOpCode,
    int ResultCode,
    ControlResult Result,
    // Response Parameter bytes, present only for Spin Down.
    IReadOnlyList<int> Parameter)
{
    private const string Name = "Fitness Machine Control Point";

    public static ControlPointResponse Decode(ReadOnlySpan<byte> value)
    {
        var r = new ByteReader(value, Name);
        var responseCode = r.UInt8("Response Code");
        if (responseCode != ControlOpCode.ResponseCode)
        {
            throw new CodecException(
                $"{Name}: expected response op code 0x80, got 0x{responseCode.ToString("x2", CultureInfo.InvariantCulture)}");
        }
        int requestOpCode = r.UInt8("Request Op Code");
        int resultCode = r.UInt8("Result Code");
        var parameter = new List<int>();
        while (r.Remaining > 0) parameter.Add(r.UInt8("Response Parameter"));
        return new ControlPointResponse(requestOpCode, resultCode, ResultFor(resultCode), parameter);
    }

    private static ControlResult ResultFor(int code) => code switch
    {
        ControlResultCode.Success => ControlResult.Success,
        ControlResultCode.OpCodeNotSupported => ControlResult.OpCodeNotSupported,
        ControlResultCode.InvalidParameter => ControlResult.InvalidParameter,
        ControlResultCode.OperationFailed => ControlResult.OperationFailed,
        ControlResultCode.ControlNotPermitted => ControlResult.ControlNotPermitted,
        _ => ControlResult.Unknown,
    };
}

// Encoders for control point writes, FTMS v1.0 Table 4.15.
public static class ControlPointCommands
{
    public static byte[] RequestControl() => [ControlOpCode.RequestControl];

    public static byte[] Reset() => [ControlOpCode.Reset];

    public static byte[] StartOrResume() => [ControlOpCode.StartOrResume];

    public static byte[] StopOrPause(StopOrPauseAction action) => action switch
    {
        StopOrPauseAction.Stop => [ControlOpCode.StopOrPause, 0x01],
        StopOrPauseAction.Pause => [ControlOpCode.StopOrPause, 0x02],
        _ => throw new ArgumentOutOfRangeException(nameof(action), action, "Only stop or pause can be sent."),
    };

    // Target Power: sint16 watts, resolution 1 W. Values outside sint16 saturate.
    public static byte[] SetTargetPower(double watts)
    {
        var (low, high) = SInt16Bytes(watts);
        return [ControlOpCode.SetTargetPower, low, high];
    }

    // Wind sint16 at 0.001 m/s, grade sint16 at 0.01 %, Crr uint8 at 0.0001,
    // Cw uint8 at 0.01 kg/m (FTMS Table 4.20).
    public static byte[] SetIndoorBikeSimulation(IndoorBikeSimulation simulation)
    {
        var (windLow, windHigh) = SInt16Bytes(simulation.WindSpeedMps * 1000);
        var (gradeLow, gradeHigh) = SInt16Bytes(simulation.GradePercent * 100);
        return
        [
            ControlOpCode.SetIndoorBikeSimulation,
            windLow,
            windHigh,
            gradeLow,
            gradeHigh,
            (byte)JsMath.RoundClamped(simulation.Crr * 10000, 0, 0xFF),
            (byte)JsMath.RoundClamped(simulation.Cw * 100, 0, 0xFF),
        ];
    }

    private static (byte Low, byte High) SInt16Bytes(double value)
    {
        var unsigned = (ushort)(short)JsMath.RoundClamped(value, short.MinValue, short.MaxValue);
        return ((byte)(unsigned & 0xFF), (byte)(unsigned >> 8));
    }
}
