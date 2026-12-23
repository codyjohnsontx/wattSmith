# Wattsmith

Wattsmith is an open-source indoor cycling training workspace. Build or import structured FTP-based workouts, export them for other training apps, and analyze completed rides. Riding those workouts on a smart trainer is planned for a WattSmith desktop app for Mac and Windows (Bluetooth first, ANT+ next), which cannot ride a workout yet; see the [desktop app map](https://github.com/codyjohnsontx/wattSmith/issues/33).

## Features

### Available now

- **Workout builder**: FTP-based targets, ramps, ranges, nested repeats, reusable blocks, text cues, charting, validation, undo/redo, and unsaved-change protection.
- **Workout library**: a cloud library with search, filters, favorites, inline rename, duplication, deletion, and starter templates. Legacy browser-local workouts can be migrated into it once; local data is not automatically deleted.
- **Import**: `.zwo`, `.erg` and `.mrc` files from the Library tab (button or drag-drop) open as an unsaved builder draft, with a warnings report for anything the importer skipped or approximated. Zwift free-ride blocks import as hatched blocks with no ERG target.
- **Export**: `.mrc` percentage and `.erg` watt files with previews, file naming, validation warnings, and text cues, checked by round-trip parsing and committed golden fixtures ([export testing](docs/export-testing.md)).
- **Ride analysis**: power coverage, weighted power, IF, estimated TSS, Wattsmith zones, peak efforts, variability, durability comparisons, and data-quality notes, calculated with the FTP effective on the ride date from dated FTP history. Today the rides come from the optional Strava connection or the synthetic demo; FIT/TCX file import is roadmap work.
- **Analysis to workout**: pick a peak demand from a ride and get an explained, editable workout draft (target, repeats, recovery) before anything is saved.
- **Public demo**: [`/demo`](http://localhost:3000/demo) runs the same analysis engine and UI on synthetic data with no sign-in.
- **Accounts**: Auth.js sign-in with GitHub, and Prisma/Postgres storage for profiles, FTP history and workouts. Stored profile, FTP-history, workout and activity routes are scoped to the signed-in athlete.
- **Strava analysis (optional, off by default)**: a separate, revocable Strava connection with encrypted tokens and caches capped at seven days. See [Strava (optional, off by default)](#strava-optional-off-by-default).

### Riding a workout (desktop app, planned)

Riding moves out of the browser into a planned WattSmith desktop app for Mac and Windows, to be written in C# on .NET. It will control a smart trainer (first target: Wahoo KICKR CORE) over Bluetooth first, with ANT+ after Bluetooth riding ships, and keep each finished ride on the computer as a FIT file. The build order and decisions are on the [desktop app map](https://github.com/codyjohnsontx/wattSmith/issues/33). What the app does today is described in [Desktop app (early)](#desktop-app-early).

The website keeps building, importing and exporting workouts and analyzing rides. The TypeScript workout engine, simulated trainer and FIT encoder under `src/lib/ride` stay merged and tested in CI; they are the source the desktop app ports from. The browser trainer layer from [pull request 20](https://github.com/codyjohnsontx/wattSmith/pull/20) was not merged and stays on its branch as a reference for the C# port.

## Development

```bash
npm ci
cp .env.example .env.local
npm run db:generate
npm run db:migrate
npm run dev
```

`db:migrate` uses Prisma's non-destructive deploy workflow for the configured database. Use `db:migrate:dev` only with a disposable local development database that can safely support Prisma shadow-database operations.

Open `http://localhost:3000`. The credential-free reviewer path is `http://localhost:3000/demo`.

Required services and credentials are documented in [`.env.example`](.env.example). GitHub remains the application sign-in provider; Strava is connected separately and can be revoked without changing the Wattsmith account.

## Desktop app (early)

A desktop app for riding workouts on a smart trainer is starting in [`desktop/`](desktop). It is a .NET 11 app built with [Avalonia](https://avaloniaui.net/) 12 for macOS, Windows and Linux. Today it has an "Open file" button and a **KICKR check**: one button that runs a fixed hardware script against a trainer (see [Running the KICKR check](#running-the-kickr-check)). The Mac app talks to Bluetooth through Apple's CoreBluetooth, the Windows app through the Windows Bluetooth LE API, and the Linux app has no Bluetooth, so it cannot run the check. Neither Bluetooth adapter has run against a real trainer yet: the Mac one is built in CI and waits for its first KICKR CORE run, and the Windows one is **not hardware-verified**. The code that reads and writes the trainer's Bluetooth messages is tested against byte vectors from the Bluetooth specifications, and the check script is tested against a software fake trainer in CI. The app does not talk to the website. Builds are not signed with an Apple or Microsoft developer certificate and are meant for testing.

### Building it yourself

Install the [.NET 11 SDK](https://dotnet.microsoft.com/download/dotnet/11.0). On Linux or Windows:

```bash
cd desktop
dotnet build WattSmith.slnx
dotnet test WattSmith.slnx
dotnet run --project src/WattSmith.Desktop
```

Built on Windows, `WattSmith.Desktop` targets the Windows framework and includes the Windows Bluetooth adapter. Built on Linux it is the Linux app, which has no Bluetooth adapter and cannot run the KICKR check.

The macOS app (`src/WattSmith.Mac`) targets the `net11.0-macos` framework because it uses Apple's Bluetooth API through that framework. It builds only on a Mac, with the `macos` workload and the Xcode version that workload requires. The macOS job in the [Desktop workflow](.github/workflows/desktop.yml) pins a .NET SDK, workload and Xcode that work together, so install those versions. Xcode 27.3 needs macOS 26.6 or newer. Then:

```bash
cd desktop
dotnet build src/WattSmith.Mac/WattSmith.Mac.csproj -c Release
open src/WattSmith.Mac/bin/Release/net11.0-macos/osx-arm64/WattSmith.app
```

If your Mac cannot run that Xcode, download the build from CI instead.

### Downloading a CI build

The [Desktop workflow](.github/workflows/desktop.yml) builds and tests the app on Linux, Windows and macOS for every change under `desktop/`, and attaches the Mac and Windows apps to each run. Downloading them needs a signed-in GitHub account. GitHub keeps them for 90 days.

1. Open the repository's **Actions** tab and choose the **Desktop** workflow.
2. Open a green run and scroll to **Artifacts** at the bottom of the page.
3. Download `WattSmith-macos-arm64.zip` (Mac with Apple silicon, macOS 14 or newer) or `WattSmith-windows-x64` (64-bit Windows 10 version 2004 or newer).

**macOS, first open.** The app has an ad-hoc signature, not an Apple Developer ID, so macOS blocks the first open of a downloaded copy. You only need to do this once per download:

1. Double-click the zip to get `WattSmith.app`. You can move it to Applications.
2. Double-click `WattSmith.app`. macOS says it could not verify the app. Click **Done**.
3. Open **System Settings > Privacy & Security**, scroll down to **Security**, and click **Open Anyway** next to the WattSmith message. The button is there for about an hour after the blocked open.
4. Confirm with your password or Touch ID, then click **Open Anyway** in the dialog that follows.

After that, WattSmith opens with a normal double-click.

**Windows, first open.** Unzip the download and run `WattSmith.exe`. If Microsoft Defender SmartScreen says it protected your PC, click **More info**, then **Run anyway**.

### Running the KICKR check

The check is a fixed script: scan for the trainer, connect, list its services, read its power range, take control, set 150 W and hold for 30 s, set 250 W and hold for 30 s, then ask you to unplug the trainer for 10 s, reconnect by itself and send 250 W again. At the end it saves a text report and a byte capture (`kickr-core-<firmware>.json`, the same capture format the trainer code's tests read) in `Documents/WattSmith/KICKR check/<date and time>/`.

1. Close every other app that can connect to the trainer (Zwift, the Wahoo app, a browser tab). A trainer accepts one controller at a time.
2. Plug the trainer in, put the bike on it, and open WattSmith.
3. Click **KICKR check**. Turn on **Show every nearby device** only if a normal run cannot find the trainer; the app then lists every nearby device for 10 s and picks the one whose name contains "KICKR". The names and identifiers of other devices appear only on screen. The saved files contain the number of devices seen and the name and identifier of the picked trainer.
4. Click **Run KICKR check**. On a Mac, the first run asks for two permissions: access to files in your Documents folder, and Bluetooth. Click **Allow** for both. The check saves its report and capture in Documents, and it does not start if it cannot write there. An ad-hoc signed build may ask again after each new build.
5. When the yellow box says so, pedal at a steady 85 to 90 rpm, and keep pedaling through both holds. The trainer refuses a target power while its flywheel is stopped.
6. When it says to unplug, pull the trainer's power cable, wait 10 s, and plug it back in. Keep pedaling once it has reconnected.
7. When the result line appears, click **Open the report folder**. The result is "passed" only when every step passed. "Completed with warnings" means the script finished but something was off, such as a hold that missed its target, and each warning is named under the result.

Closing the window during a run stops the check, releases the trainer and saves what was recorded before the window closes. If the files cannot be saved, the window stays open with a **Save the files again** button. Closing it then tries to save once more, and if that fails too, closing it again discards the run.

## Strava (optional, off by default)

Strava is off unless `STRAVA_CLIENT_ID` is set. Strava requires a paid Strava subscription for Standard Tier API applications (Extended Access Tier applications are exempt but need Strava's review). Wattsmith would run as a Standard Tier application, so the planned public deployment will run with Strava off. With it off, the Activities page, the Strava connection link in settings, and every `/api/integrations/strava/*` and `/api/activities/*` route are switched off (the routes return `404` with code `strava_disabled`; for `/api/activities/*` that applies to signed-in callers, since anonymous callers get `401` from the auth proxy first). The one exception is disconnecting: `DELETE /api/integrations/strava` stays available, and settings shows a "Disconnect Strava" button to anyone who still has a stored connection, so they can always remove it. The rest of Wattsmith and the `/demo` page work unchanged.

Ride recording is planned for the [desktop app](https://github.com/codyjohnsontx/wattSmith/issues/33), not the website, so the website has no `.fit` ride download.

To turn Strava on for your own deployment, create a Strava API application and fill in the `STRAVA_*` values in `.env.local`.

## Validation

```bash
npx tsc --noEmit
npm run test
npm run lint
npm run build
```

The optional public-demo browser smoke flow runs with `npm run test:e2e` and writes desktop/mobile screenshots under `output/playwright/`.

See the [product roadmap](docs/roadmap.md), [testing debt](docs/testing-tech-debt.md), [export verification notes](docs/export-testing.md), and the [browser trainer checklist (earlier work, PR 20)](docs/hardware-testing.md). A production demo URL will replace the local `/demo` link once the planned public deployment lands.

## Contributing

Issues and pull requests are welcome. Please run the validation commands above before opening a pull request, and keep changes focused on a single concern.

## License

Wattsmith is released under the [MIT License](LICENSE).
