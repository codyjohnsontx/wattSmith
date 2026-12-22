using Avalonia;
using Avalonia.Headless;

[assembly: AvaloniaTestApplication(typeof(WattSmith.App.Tests.TestAppBuilder))]

namespace WattSmith.App.Tests;

public static class TestAppBuilder
{
    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions());
}
