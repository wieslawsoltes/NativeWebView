---
title: "Render Modes"
---

# Render Modes

Choose `Embedded` for native hosting or `Composited` when the browser needs to share Avalonia's visual tree.

## Embedded

`Embedded` hosts the native child view directly.

Use it when you need:

- the most native input and media behavior,
- lowest translation overhead,
- platform-default browser composition.

Trade-off:

- native airspace rules apply, so Avalonia content may not overlap the browser surface predictably.

## Composited

`Composited` draws live browser content inside Avalonia so that sibling controls can appear above it. `FrameTransport` reports the active transport as `CpuBitmap`, `SharedGpuTexture`, or `None`.

| Platform | Composited transport |
| --- | --- |
| Windows | `SharedGpuTexture` in a Windows-targeted build on Windows 10 version 2004 or later. Automatically uses a zero-copy ANGLE/Skia path when hardware ANGLE D3D11 + Skia OpenGL is active and falls back automatically to Avalonia `ICompositionGpuInterop` shared D3D11 textures (`CompositedFrameRateLimit` defaults to `null` for uncapped native refresh rate). See [Windows Composited rendering](../platforms/windows.md#composited-rendering) for target framework, runtime requirements, and mode-switching details. |
| macOS | `CpuBitmap` from the native WKWebView host. The native view remains attached for browser input. |
| Linux, Android, iOS, Browser | Embedded hosting. |

`GpuSurface` and `Offscreen` retain their original enum values for source and serialized data compatibility. New code can use `Composited` and check the matching `CompositedRendering` capability.

## Capability Checks

Check `SupportsRenderMode` before switching. Windows resolves compositor support after attachment to the window.

```csharp
if (WebViewControl.SupportsRenderMode(NativeWebViewRenderMode.Composited))
{
    WebViewControl.RenderMode = NativeWebViewRenderMode.Composited;
}
```

## Frame Capture APIs

Backends with `RenderFrameCapture` expose CPU frame export through:

- `CaptureRenderFrameAsync`
- `SaveRenderFrameAsync`
- `SaveRenderFrameWithMetadataAsync`

`RenderStatistics` and `ResetRenderStatistics` are available for both composited transports. Windows GPU diagnostics expose four counters.

- `CompositedCaptureNotificationCount` counts Windows Graphics Capture frame-arrival notifications.
- `CompositedDroppedFrameCount` counts frames the presenter dequeues and discards outside the software rate limit. Drops within Windows Graphics Capture require separate tracing.
- `CompositedThrottledFrameCount` counts frames the presenter replaces with newer frames while applying the software rate limit.
- `CompositedSurfaceUpdateCount` counts completed updates to the Avalonia surface.

One-shot PNG snapshots use the separate `EmbeddedSnapshotCapture` capability.

See the [desktop sample](../getting-started/sample-feature-explorer.md) to switch modes while testing a video and an Avalonia overlay.

## macOS Composited Passthrough

The macOS host can show the native view through `SetCompositedPassthroughOverride(true)` when video fidelity takes priority. The native view can cover Avalonia overlays while passthrough is active. The `Composited` mode defaults to bitmap composition.

## Diagnostics Signals

Inspect these values when capture paths are not behaving as expected:

- `IsUsingSyntheticFrameSource`
- `RenderDiagnosticsMessage`
- `RenderStatistics.LastFrameOrigin`
- `RenderStatistics.LastFailureMessage`

## Related

- [NativeWebView](../controls/nativewebview.md)
- [Native Handle Interop](native-handle-interop.md)
