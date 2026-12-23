using WattSmith.Ftms.Gatt;

namespace WattSmith.App;

// What the platform head (the Mac or Windows app) provides before the app starts.
public static class AppServices
{
    // Creates the operating system's Bluetooth adapter. Null where the build
    // has none (Linux), so only the fake trainer is offered there.
    public static Func<IBluetoothCentral>? CreateBluetoothCentral { get; set; }

    // Shown next to the check, for example "macOS CoreBluetooth".
    public static string BluetoothDescription { get; set; } = "none in this build";

    // Folder the KICKR check saves its report and capture in.
    public static string ChecksFolder { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "WattSmith", "KICKR check");
}
