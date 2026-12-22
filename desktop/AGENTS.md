# Desktop app

This folder is the WattSmith desktop app: C# on .NET 11 with Avalonia 12. The repository root `AGENTS.md` is about the Next.js website and does not apply here.

- `WattSmith.slnx` holds every project that builds on Linux and Windows. `src/WattSmith.Mac` is left out because it targets `net11.0-macos` and builds only on macOS; build it by path there.
- `src/WattSmith.Core`: platform-free code. No Avalonia or operating system references.
- `src/WattSmith.App`: screens shared by every platform.
- `src/WattSmith.Desktop`: the Linux and Windows app.
- `src/WattSmith.Mac`: the macOS app. Its `Info.plist` holds the Bluetooth usage sentence that macOS requires before an app may use Bluetooth.
- `tests/WattSmith.App.Tests`: headless screen tests (`Avalonia.Headless.XUnit`, `[AvaloniaFact]`).
- Package versions live in `Directory.Packages.props`. Warnings are errors.
- Check changes with `dotnet build WattSmith.slnx` and `dotnet test WattSmith.slnx` from this folder. CI is `.github/workflows/desktop.yml`.
