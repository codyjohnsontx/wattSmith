using System.Globalization;

namespace WattSmith.Ftms.Gatt;

// Assigned numbers (Bluetooth SIG assigned_numbers/uuids).
public static class Services
{
    public static readonly Guid FitnessMachine = BluetoothUuids.FromShort(0x1826);
    public static readonly Guid CyclingPower = BluetoothUuids.FromShort(0x1818);
    public static readonly Guid CyclingSpeedAndCadence = BluetoothUuids.FromShort(0x1816);
    public static readonly Guid HeartRate = BluetoothUuids.FromShort(0x180D);
    public static readonly Guid DeviceInformation = BluetoothUuids.FromShort(0x180A);
    // Wahoo's proprietary service; its trainer characteristic lives under Cycling Power.
    public static readonly Guid Wahoo = Guid.Parse("a026ee01-0a7d-4ab3-97fa-f1500f9feb8b");
}

public static class Characteristics
{
    public static readonly Guid FitnessMachineFeature = BluetoothUuids.FromShort(0x2ACC);
    public static readonly Guid IndoorBikeData = BluetoothUuids.FromShort(0x2AD2);
    public static readonly Guid SupportedPowerRange = BluetoothUuids.FromShort(0x2AD8);
    public static readonly Guid FitnessMachineControlPoint = BluetoothUuids.FromShort(0x2AD9);
    public static readonly Guid FitnessMachineStatus = BluetoothUuids.FromShort(0x2ADA);
    public static readonly Guid CyclingPowerMeasurement = BluetoothUuids.FromShort(0x2A63);
    public static readonly Guid CyclingPowerFeature = BluetoothUuids.FromShort(0x2A65);
    public static readonly Guid HeartRateMeasurement = BluetoothUuids.FromShort(0x2A37);
    public static readonly Guid ManufacturerName = BluetoothUuids.FromShort(0x2A29);
    public static readonly Guid ModelNumber = BluetoothUuids.FromShort(0x2A24);
    public static readonly Guid FirmwareRevision = BluetoothUuids.FromShort(0x2A26);
    public static readonly Guid HardwareRevision = BluetoothUuids.FromShort(0x2A27);
    public static readonly Guid SoftwareRevision = BluetoothUuids.FromShort(0x2A28);
    public static readonly Guid WahooTrainer = Guid.Parse("a026e005-0a7d-4ab3-97fa-f1500f9feb8b");
}

public static class BluetoothUuids
{
    private const string BaseSuffix = "-0000-1000-8000-00805f9b34fb";

    // Built on first use, after Services and Characteristics, which call FromShort.
    private static class Known
    {
        public static readonly Dictionary<Guid, string> Names = new()
        {
            [Services.FitnessMachine] = "fitnessMachine",
            [Services.CyclingPower] = "cyclingPower",
            [Services.CyclingSpeedAndCadence] = "cyclingSpeedAndCadence",
            [Services.HeartRate] = "heartRate",
            [Services.DeviceInformation] = "deviceInformation",
            [Services.Wahoo] = "wahoo",
            [Characteristics.FitnessMachineFeature] = "fitnessMachineFeature",
            [Characteristics.IndoorBikeData] = "indoorBikeData",
            [Characteristics.SupportedPowerRange] = "supportedPowerRange",
            [Characteristics.FitnessMachineControlPoint] = "fitnessMachineControlPoint",
            [Characteristics.FitnessMachineStatus] = "fitnessMachineStatus",
            [Characteristics.CyclingPowerMeasurement] = "cyclingPowerMeasurement",
            [Characteristics.CyclingPowerFeature] = "cyclingPowerFeature",
            [Characteristics.HeartRateMeasurement] = "heartRateMeasurement",
            [Characteristics.ManufacturerName] = "manufacturerName",
            [Characteristics.ModelNumber] = "modelNumber",
            [Characteristics.FirmwareRevision] = "firmwareRevision",
            [Characteristics.HardwareRevision] = "hardwareRevision",
            [Characteristics.SoftwareRevision] = "softwareRevision",
            [Characteristics.WahooTrainer] = "wahooTrainer",
        };
    }

    // Expands a 16-bit assigned number to its full 128-bit UUID.
    public static Guid FromShort(ushort uuid) =>
        Guid.Parse(string.Create(CultureInfo.InvariantCulture, $"0000{uuid:x4}{BaseSuffix}"));

    // "fitnessMachine (0x1826)" for known UUIDs, "0xABCD" for other assigned
    // numbers, the full lowercase UUID otherwise.
    public static string Describe(Guid uuid)
    {
        var full = uuid.ToString("D");
        var id = full.StartsWith("0000", StringComparison.Ordinal) && full.EndsWith(BaseSuffix, StringComparison.Ordinal)
            ? "0x" + full.Substring(4, 4).ToUpperInvariant()
            : full;
        return Known.Names.TryGetValue(uuid, out var name) ? $"{name} ({id})" : id;
    }
}
