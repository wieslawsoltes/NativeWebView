---
title: "Windows"
---

# Windows

## Backend

- Package: `NativeWebView.Platform.Windows`
- Platform enum: `NativeWebViewPlatform.Windows`
- Native engine: Microsoft Edge WebView2

## Current Repo Implementation Status

- `NativeWebView`: implemented. The control now creates a real child HWND and WebView2 controller when hosted through the Avalonia `NativeWebView` control.
- `NativeWebDialog`: implemented. The backend now creates a real top-level HWND and hosts the WebView2 runtime inside it.
- `WebAuthenticationBroker`: implemented through the Windows dialog runtime and a WebView2-backed auth window.
- Check `NativeWebViewPlatformImplementationStatusMatrix.Get(NativeWebViewPlatform.Windows)` in code when you need the honest current repo status.

## Composited Rendering

To select `NativeWebViewRenderMode.Composited` on Windows, reference `NativeWebView.Platform.Windows` and set a Windows-specific target framework in the app project.

```xml
<PropertyGroup>
  <TargetFramework>net10.0-windows10.0.19041.0</TargetFramework>
</PropertyGroup>
```

Use `net11.0-windows10.0.19041.0` for .NET 11. The Windows target selects the backend build that includes the GPU presenter. The generic `net10.0` and `net11.0` targets select the Embedded-only build.

The Windows SDK version in the target framework supplies the C# bindings for `Windows.UI.Composition` and `Windows.Graphics.Capture`. No extra configuration or additional NuGet packages are required to enable GPU composition: select `RenderMode = NativeWebViewRenderMode.Composited` and the presenter chooses the fastest available transport automatically:

1. **ANGLE/Skia zero-copy (automatic primary path):** When Avalonia renders with hardware ANGLE D3D11 and Skia OpenGL (software rasterizers such as SwiftShader and WARP are automatically rejected), the presenter captures WebView2 directly on ANGLE's `ID3D11Device`, aliases capture pool textures into OpenGL via `EGL_ANGLE_image_d3d11_texture`, and draws borrowed Skia images on Avalonia's render thread with zero per-frame GPU copies.
2. **Avalonia `ICompositionGpuInterop` shared D3D11 texture (automatic fallback):** If ANGLE/Skia zero-copy is unavailable, fails at runtime, or is explicitly disabled by setting the environment variable `NATIVEWEBVIEW_WINDOWS_DISABLE_ZERO_COPY=1`, the presenter falls back automatically to copying frames into a reusable shared D3D11 texture imported through Avalonia's `ICompositionGpuInterop` surface path. If GPU composition cannot run at all, the control falls back to `Embedded`.

See the [Microsoft C#/WinRT documentation](https://learn.microsoft.com/en-us/windows/apps/develop/platform/csharp-winrt/).

The presenter requires Windows 10 version 2004 or later, an available Windows Graphics Capture session, and an Avalonia renderer that can import shared D3D11 textures. Check `SupportsRenderMode(NativeWebViewRenderMode.Composited)` after the control is attached and the window renderer is initialized.

### Frame Rate and Pacing

You do **not** need to configure FPS in code. `CompositedFrameRateLimit` defaults to `null` (uncapped), so composited presentation tracks your display's native refresh rate automatically. On Windows 11 24H2 and later (build 26100+), the presenter automatically requests a 1 ms minimum interval between capture updates so high-refresh displays (120/144/165/240 Hz) are not capped at 60 Hz; on 60 Hz displays or earlier Windows builds, presentation runs at the system/display cadence (~60 Hz). The rate of completed surface updates also depends on the page content and graphics hardware. See [GraphicsCaptureSession.MinUpdateInterval](https://learn.microsoft.com/en-us/uwp/api/windows.graphics.capture.graphicscapturesession.minupdateinterval).

Set `CompositedFrameRateLimit` to a positive integer only when you want to cap presentation below the display refresh rate to reduce GPU or power usage (for example, `webView.CompositedFrameRateLimit = 30`). Set it back to `null` to restore uncapped native refresh rate. (`RenderFramesPerSecond` applies only to the bitmap frame pump such as macOS `CpuBitmap`, not the Windows GPU `Composited` presenter.)

When rate-limited, the presenter keeps capture active and replaces its pending frame as newer frames arrive. It can follow capture timestamps when the capture rate is close to the limit, and a stall or long gap between completed updates makes the next update wait for spacing from the previous completion.

In uncapped zero-copy mode, the presenter buffers up to two capture frames in a FIFO queue to absorb capture/VSync phase jitter and automatically pauses its render-thread animation loop when the page is static. On the `ICompositionGpuInterop` fallback path (and whenever a frame-rate limit is active), capture continues while Avalonia consumes the texture, keeping one pending frame and replacing it with the newest frame until the next presentation slot.

Reattaching the same browser in `Composited` mode preserves its document and history. Hidden views, minimized windows, and views scrolled entirely outside the viewport release capture resources and resume rendering when shown. Zero opacity on the view or an Avalonia ancestor pauses capture and releases the frame buffers. The presenter briefly retains the D3D11 device for fast opacity changes. During continuous resize, the presenter scales the current surface and updates the WebView2 viewport, frame pool, and shared texture in place once the bounds settle, reusing the D3D11 device and capture session.

Switching between `Embedded` and `Composited` recreates the WebView2 controller and reloads the current URL with the same browser profile. In-page state and history can reset. Both modes support one-shot PNG snapshots of the browser viewport through `CaptureSnapshotAsync()`.

In both modes, Tab enters the first focusable element on the page and Shift+Tab enters the last. If keyboard focus reaches the view during startup, the request is applied when the first requested page is ready, provided the view still has focus. This includes pages requested from `CoreWebView2Initialized` and replacements requested when canceling the initial navigation. While waiting for the page, the view retains Avalonia keyboard focus and Tab can still move it to another control. Tabbing past either end of the page returns focus to the next or previous Avalonia control in the window's tab order.

The [desktop sample](../getting-started/sample-feature-explorer.md) demonstrates mode switching, video playback, and Avalonia overlays. Its counter measures completed updates to the Avalonia surface. The `NativeWebView.Sample.WindowsGpu` project provides a standalone throughput benchmark.

## Browser Process Recovery

If the WebView2 browser process exits unexpectedly after initialization, both `Embedded` and `Composited` report a failed `NavigationCompleted` event with error `browser-process-failed`. The backend recreates the controller in the selected mode with the same browser profile and loads the last requested or reached URL, including committed pages whose responses are still streaming. Same-document URL changes from fragments or the History API update both recovery and `CurrentUrl`. In-page state and navigation history can reset. Composited presentation resumes with a new capture session. If automatic recovery fails, the backend reports `browser-process-recovery-failed`.

If the browser exits during document-start script registration, the backend ends its wait for registration and retries initialization once in the same mode.

Pass absolute URLs to `Navigate` and `StartDownloadAsync` on Windows. A rejected relative URL leaves the previous recovery target in place. Windows uses WebView2's canonical URL form to track requests, including internationalized host names and apostrophes in HTTP query strings.
`Navigate` can also run a `javascript:` URL as a one-time command. It keeps the last document URL available for recovery and lets WebView2 report any URL change caused by the script.

Snapshots interrupted by a process exit complete with `null`. Pending print and PDF export requests report failure. After browser recovery or a mode switch, `PrintAsync` reports failure until WebView2 has parsed the requested document or reports a successful load. An explicit same-document selection can make the original document printable if the initial navigation was canceled before committing. In Avalonia hosts, Windows prepares the PDF destination directory off the UI thread. Cancellation or a switch to a new document during that preparation ends the request before WebView2 starts writing. WebView2 can still finish writing the requested PDF if the native operation is already underway.

Pending download starts from the closed controller fail. Active transfers and downloads waiting for a destination are marked failed. The next download can start on the replacement controller. A programmatic download request also fails if navigation displays a document without starting a transfer, so later downloads can proceed.

A main-frame renderer exit reports `renderer-process-failed`. The backend attempts to reload the page on the existing controller and allows one automatic reload per 30 seconds. A replacement navigation takes over recovery when its document loads. The pending reload resumes if the replacement ends before loading a document, including when a redirect is canceled. If WebView2 reports no navigation decision for the replacement, the pending reload resumes after a wait of up to two seconds. An application can also call `Reload()`. Script and snapshot access resumes when the replacement document loads, including an HTML error response served by the site. If Tab or Shift+Tab selects the view during recovery, focus enters the replacement page when it loads, provided the view still has keyboard focus.

## Platform Engine Capability

- Embedded view
- Browser viewport snapshots (PNG)
- Dialog
- Authentication broker
- DevTools, context menu, status bar, zoom
- Printing and print UI
- New window and resource request interception
- Environment and controller options
- Native handles
- Cookie manager and command manager
- Downloads

## Registration

```csharp
factory.UseNativeWebViewWindows();
```

## Diagnostics Notes

Use `NATIVEWEBVIEW_WEBVIEW2_RUNTIME_PATH` when you need an explicit runtime path override. If it is set, the path must exist.

Windows apps that host `NativeWebView` through Avalonia `NativeControlHost` need an application manifest with supported OS declarations. The desktop sample now includes `app.manifest`; custom Windows hosts should ship the same kind of manifest to avoid the Avalonia child-window creation failure.

When WebView2 rejects controller options with an invalid-argument failure, the Windows backend now retries controller creation without those options so initialization can still succeed on runtimes that do not accept the requested profile or locale settings.

## Proxy Notes

- WebView2 can be configured via environment options and Chromium proxy arguments.
- `NativeWebViewWindowsProxyArgumentsBuilder` converts shared proxy options into `AdditionalBrowserArguments` payloads for WebView2-style integrations.
- The Windows `NativeWebView` and `NativeWebDialog` runtime paths apply per-instance proxy settings by merging them into WebView2 `AdditionalBrowserArguments`.

## Authentication Notes

- The current Windows `WebAuthenticationBroker` implementation uses a dedicated dialog-hosted WebView2 session and completes when navigation reaches the callback scheme/host/path.
- `UseHttpPost` is not currently implemented on the Windows runtime path.

## Download Notes

- Windows advertises `NativeWebViewFeature.Downloads` for `NativeWebView` and `NativeWebDialog`.
- In both render modes, the context menu uses WebView2's native Save As picker for links, media, and whole pages. Whole-page saves use WebView2's page formats, including complete HTML with a resource folder and single-file MHTML. **Save link as** can save inline content. File transfers started by the picker raise `DownloadStarting` with the selected destination. The desktop sample accepts that destination for explicit saves and the WebView2 default for ordinary downloads. If an existing file is selected, the sample asks before allowing the transfer to replace it, because `DownloadStarting` carries the path without the picker's overwrite decision. The sample closes that confirmation if the transfer fails or is canceled.
- Accept the supplied `DestinationPath` or set a new path in `DownloadStarting` before completing the destination-selection deferral. The `StartDownloadAsync` token cancels the request until the transfer is accepted, including while waiting for the response or for a destination. Canceling the item during destination selection ends that wait and releases the queue. After `DownloadStarted` fires, use the item's `CancelAsync()` to cancel the transfer.
- `StartDownloadAsync` uses a separate hidden controller in the view's WebView2 environment and profile. It shares profile cookies and forwards `WebResourceRequested`. The `NavigationStarted` event can still cancel a start. Page downloads run independently, including requests to the same URL. The hidden controller closes when it has no remaining work.
- With `AllowOverwrite` disabled, the app publishes a completed staged file by renaming it on the destination volume. Deep paths can use a private staging folder in the destination directory or a writable ancestor on the same volume. The search can continue past ancestors that deny staging and across a junction when Windows confirms both sides are on the same volume. For compact staging, Windows applies the destination folder's NTFS compression, inherited access rules, and mandatory integrity label. If the destination is a junction or symbolic link, these settings come from its target folder. If direct access to the folder's attributes or security information is denied, the app creates an empty file there to read the inherited settings. Windows deletes the empty file on close. The rename preserves NTFS data streams such as `Zone.Identifier` and supports folders that grant write access at creation. Later changes to the destination's inheritable rules apply to the published file as they would to a file created directly there. Cancellation and browser recovery clean up the transfer's staging files. The item snapshot disables pause, resume, and cancel when WebView2 finishes the transfer, including during publication. If the destination exists at start, retry, or publication, the item fails with `download-destination-exists` and preserves the existing file. Windows retries transient sharing violations during publication and cleanup. If publication fails and the staged file is still available, the item's error reports its path.
- An inline response fails a `StartDownloadAsync` request as soon as WebView2 commits the document. The queue resumes and the displayed page stays in place. This early `NavigationCompleted` event reports `download-no-attachment` with `HttpStatusCode` unset. Script URLs with the `javascript:` scheme fail with `ArgumentException` before entering the queue. A request for a fragment in the current document applies the fragment and completes with an error.
- Progress, completion, cancellation, failure, and native pause/resume are surfaced through download item snapshots when WebView2 supports the action. Resumable interruptions appear as `Paused` and remain available after `ClearCompleted()`. A retry matched to a unique active transfer keeps its item and destination. In Avalonia hosts, Windows checks the retry destination on a worker while WebView2 waits, and cancellation can end the retry during that check. If the server returns a full response of a different size, the item uses the new total. When the retry matches multiple transfers, the affected items fail with `ambiguous-download-retry`.
- Disposing a view or switching modes stops pending programmatic navigations. Accepted downloads can finish on a retained controller, including retries already queued when the view closes. A transfer on a retained controller fails with `retained-download-idle-timeout` after one minute without byte progress or an explicit resume. The controller closes once its last transfer reaches a terminal state.
- Restart is not advertised in this iteration.

## Direct connections

`Proxy.NoProxy = true` requests direct connections before initialization. See [NoProxy configuration and qualification](../rendering/no-proxy.md) for runtime requirements, macOS storage isolation, and release gates.
