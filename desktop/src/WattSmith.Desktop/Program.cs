using Avalonia;

namespace WattSmith.Desktop;

internal static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
#if WINDOWS
        App.AppServices.CreateBluetoothCentral = () => new WattSmith.Bluetooth.Windows.WindowsBluetoothCentral();
        App.AppServices.BluetoothDescription = "Windows Bluetooth LE (not hardware-verified)";
#endif
        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    // Also used by the visual designer.
    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App.App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();
}
