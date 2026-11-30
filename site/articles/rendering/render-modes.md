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
| macOS | `SharedGpuTexture` using hardware WindowServer underlay compositing (`WKWebView` positioned `NSWindowBelow` Avalonia's transparent Metal/OpenGL layer with an `SKBlendMode.Clear`/`DstOut` region and overlay-aware `NSEvent` input routing) for full native 60/120 Hz scrolling, 4K/HDR `<video>` playback, and native Retina text with Avalonia overlays hardware-blended on top. Automatically falls back to zero-copy Metal `MTLBuffer` → `MTLTexture` / OpenGL GPU snapshots for non-translation `RenderTransform` (rotation/skew/scale), explicit `CompositedFrameRateLimit`, overlapping underlays, or `NATIVEWEBVIEW_MACOS_DISABLE_UNDERLAY=1`, and to `CpuBitmap` in software rendering. |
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

`RenderStatistics` and `ResetRenderStatistics` are available for both composited transports. GPU composited diagnostics expose four counters (populated by Windows Graphics Capture on Windows and by the GPU snapshot fallback on macOS; macOS hardware WindowServer underlay presents directly at native refresh without emitting snapshot notifications).

- `CompositedCaptureNotificationCount` counts captured frame-arrival notifications (Windows Graphics Capture arrivals or macOS GPU snapshot completions).
- `CompositedDroppedFrameCount` counts frames the presenter dequeues and discards outside the software rate limit. Drops within Windows Graphics Capture require separate tracing.
- `CompositedThrottledFrameCount` counts frames the presenter replaces with newer frames while applying the software rate limit.
- `CompositedSurfaceUpdateCount` counts completed updates to the Avalonia surface.

One-shot PNG snapshots use the separate `EmbeddedSnapshotCapture` capability.

See the [desktop sample](../getting-started/sample-feature-explorer.md) to switch modes while testing a video and an Avalonia overlay.

## macOS Composited Passthrough

The macOS host can also move the native `WKWebView` directly above Avalonia through `SetCompositedPassthroughOverride(true)` when native airspace priority is desired over Avalonia overlays. By default, macOS `Composited` mode uses `SharedGpuTexture` hardware WindowServer underlay compositing (with Metal/OpenGL snapshot fallback and automatic `CpuBitmap` fallback).

## Diagnostics Signals

Inspect these values when capture paths are not behaving as expected:

- `IsUsingSyntheticFrameSource`
- `RenderDiagnosticsMessage`
- `RenderStatistics.LastFrameOrigin`
- `RenderStatistics.LastFailureMessage`

## Related

- [NativeWebView](../controls/nativewebview.md)
- [Native Handle Interop](native-handle-interop.md)
