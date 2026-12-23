using Avalonia;
using WattSmith.App;
using WattSmith.Bluetooth.Mac;

namespace WattSmith.Mac;

internal static class Program
{
    public static void Main(string[] args)
    {
        AppServices.CreateBluetoothCentral = () => new MacBluetoothCentral();
        AppServices.BluetoothDescription = "macOS CoreBluetooth";
        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App.App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();
}
