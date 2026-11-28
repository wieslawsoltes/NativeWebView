---
title: "Sample Feature Explorer"
---

# Sample Feature Explorer

The desktop sample demonstrates the full surface area of the library in an Avalonia application.

## Desktop Feature Explorer

Run the desktop sample on Windows:

```bash
dotnet run --project samples/NativeWebView.Sample.Desktop -c Release -f net11.0-windows10.0.19041.0
```

Run it on macOS or Linux:

```powershell
dotnet run --project samples/NativeWebView.Sample.Desktop -c Release -f net11.0
```

Open **WebView Actions** (the three-dot button) and choose **Use Composited Mode**. Choose **Toggle Avalonia Overlay** to add a text box and button above the page. Open **Local Video Test** to try the mode with a generated video, or use **Open YouTube** or the address bar to load a video URL. Switch to **Embedded Mode** to compare. On Windows, switching reloads the current page.

The strip beneath the browser shows the current mode, frame transport, and completed compositor updates per second. A static page can show zero updates, and a video's native frame rate can limit the update rate. On-screen FPS requires a separate measurement.

In the Windows diagnostics, compare capture notifications, frames dropped by the presenter, and completed surface updates to see where frames are lost.

The sample exercises:

- `NativeWebView` navigation, messaging, printing, state, and native handles.
- Render mode switching between `Embedded` and `Composited` on supported configurations.
- Managed overlay testing for airspace verification.
- `NativeWebDialog` actions on the desktop runtime backends: Windows, macOS, and Linux.
- `WebAuthenticationBroker` flows on desktop, plus shared controller behavior used by the mobile and browser runtime paths.
- Runtime diagnostics and feature summaries.

## Deterministic Smoke Mode

Run the smoke path used by CI:

```bash
./scripts/run-desktop-sample-smoke.sh --configuration Debug
```

This path validates backend contracts and capability coverage with a predictable command-line flow.
On Windows, it runs without interactive dialogs by default. Set `NATIVEWEBVIEW_DESKTOP_RUNTIME_SMOKE=1` to opt into the interactive checks.

## Diagnostics Sample

Generate a readiness report from the diagnostics sample:

```bash
dotnet run --project samples/NativeWebView.Sample.Diagnostics/NativeWebView.Sample.Diagnostics.csproj -- \
  --platform all \
  --output artifacts/diagnostics/platform-diagnostics-report.json \
  --markdown-output artifacts/diagnostics/platform-diagnostics-report.md
```

## Mobile and Browser Sample

For mobile or browser smoke validation:

```bash
./scripts/run-mobile-browser-sample-smoke.sh --configuration Release --platform all
```

This path is the right place to validate workload-gated iOS/Android backends and the browser runtime, including popup-based browser auth.

## When to Use the Sample

Use the feature explorer when you need to verify:

- platform capability coverage before packaging,
- render mode behavior on a specific host,
- interop/native handle exposure,
- diagnostic baseline changes during CI or release work.
