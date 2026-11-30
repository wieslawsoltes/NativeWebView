---
title: "macOS"
---

# macOS

## Backend

- Package: `NativeWebView.Platform.macOS`
- Platform enum: `NativeWebViewPlatform.MacOS`
- Native engine: `WKWebView`

## Current Repo Implementation Status

- `NativeWebView`: implemented.
- `NativeWebDialog`: implemented.
- `WebAuthenticationBroker`: implemented through the macOS dialog runtime and a `WKWebView` auth window.
- Check `NativeWebViewPlatformImplementationStatusMatrix.Get(NativeWebViewPlatform.MacOS)` when you need to distinguish implemented runtime paths from broader capability contracts.

## Platform Engine Capability

- Embedded view
- GPU-composited rendering (`SharedGpuTexture` via hardware WindowServer underlay by default, with Metal zero-copy / OpenGL snapshot fallback and automatic `CpuBitmap` fallback)
- Dialog
- Authentication broker
- Context menu and zoom
- Printing and print UI
- New window and resource request interception
- Environment and controller options
- Native handles
- Cookie manager and command manager

## Registration

```csharp
factory.UseNativeWebViewMacOS();
```

## Composition Notes

macOS `Composited` mode uses **hardware WindowServer underlay compositing** by default on Avalonia's Metal and OpenGL backends: `WKWebView` runs at full native `alphaValue = 1.0` in a clipped container positioned `NSWindowBelow` Avalonia's transparent `AvnView` (`CAMetalLayer` / `CAOpenGLLayer`), while Avalonia punches an `SKBlendMode.Clear` (or `DstOut` for `Opacity < 1.0`) region so sibling Avalonia overlays (`Border`, `Flyout`, translucent cards, shadows) hardware-blend directly on top of `WKWebView`. Overlay-aware `AvnView` hit-test passthrough and a shared per-window `NSEvent` local monitor let AppKit route mouse, hover, cursor, wheel, gesture, and focus events natively to `WKWebView` whenever Avalonia's `InputHitTest` resolves to the enabled `NativeWebView` rather than an overlay above it. This delivers full 60/120 Hz ProMotion scrolling, 4K/HDR & DRM `<video>` playback, native link/text cursors, and razor-sharp native Retina text with zero snapshot capture overhead.

A disabled composited `NativeWebView` keeps rendering. AppKit stops routing input to `WKWebView` and returns keyboard focus to Avalonia when the browser owned it. A scroll gesture interrupted by disabling the browser drops its remaining momentum events. Avalonia still receives new wheel events over overlays. This also applies when an ancestor disables the control.

- For Avalonia effects such as an ancestor's blur, non-translation `RenderTransform`, explicit `CompositedFrameRateLimit`, overlapping underlays, or when `NATIVEWEBVIEW_MACOS_DISABLE_UNDERLAY=1` is set, macOS automatically switches to async `WKWebView` GPU snapshot composition (`takeSnapshotWithConfiguration:` → zero-copy page-aligned `MTLBuffer`/`MTLTexture` on Metal or direct `GL_TEXTURE_2D` upload on OpenGL), with automatic `CpuBitmap` fallback in Software rendering. When switching from an active hardware underlay, NativeWebView keeps the page visible and defers the effect until the first snapshot is drawn. The browser stays in its native underlay while Avalonia uses snapshots to draw the effect. When the effect is removed, the presenter keeps using snapshots until the updated composition has reached the render thread. A switch back to hardware underlay waits for a fully occluded window to become visible.
- `CaptureRenderFrameAsync` and `SaveRenderFrameAsync` use async `takeSnapshotWithConfiguration:` so programmatic frame capture preserves live hardware-accelerated `<video>` in all modes.
- After the first snapshot has taken over from the hardware underlay, a sufficiently blurred Retina view uses one captured pixel per logical point to reduce WebKit readback and GPU upload costs. The opening handoff snapshot and explicit capture APIs retain the native resolution.
- Set `NATIVEWEBVIEW_MACOS_DISABLE_UNDERLAY=1` to force the GPU texture snapshot path, `NATIVEWEBVIEW_MACOS_DISABLE_ZERO_COPY=1` to force the reusable Metal texture copy path, or `NATIVEWEBVIEW_MACOS_DISABLE_GPU_COMPOSITION=1` to force `CpuBitmap` fallback.
- `SetCompositedPassthroughOverride(true)` remains available to move `WKWebView` back above Avalonia's view directly. Review [Render Modes](../rendering/render-modes.md) for details.

## Proxy Notes

- Per-instance proxy application is implemented for `NativeWebView` and `NativeWebDialog` on `macOS 14+`.
- The current runtime path uses a dedicated persistent `WKWebsiteDataStore` identity derived from the instance configuration.
- Private mode uses a non-persistent `WKWebsiteDataStore`. Explicit profile names or storage paths use a dedicated persistent identity and therefore require macOS 14+.
- Explicit `http`, `https`, and `socks5` proxy servers plus bypass domains are supported.
- PAC (`AutoConfigUrl`) is not applied by the current macOS integration.

## Authentication Notes

- Embedded `NativeWebView` supports synchronous navigation cancellation from 12.0.4.9. This capability is not advertised for the macOS dialog or authentication-broker instances.
- Both WebKit action-policy callback variants honor cancellation. Register handlers before navigating, and decide synchronously.
- The embedded host supports bidirectional `chrome.webview` messaging, native URL/history state, and context-menu enablement. Retaining a `NativeWebViewInstance` across presenter replacement preserves the current page.
- Configure private storage and browser policies before native attachment. See [Controller Options](../rendering/environment-and-controller-options.md) and [NativeWebView](../controls/nativewebview.md) for platform-specific behavior and messaging requirements.
- Deterministic policy and bridge tests do not establish native OAuth, MFA, federation or RDP authentication compatibility. Verify these flows in the consuming application with the packaged runtime.

- The current macOS `WebAuthenticationBroker` implementation uses a dedicated dialog-hosted `WKWebView` session and completes when navigation reaches the callback scheme/host/path.
- `UseHttpPost` is not currently implemented on the macOS runtime path.

## Download Notes

- The embedded backend advertises `NativeWebViewFeature.Downloads` and provides a `WKDownload` delegate bridge with destination, progress, completion/failure and cancellation handling.
- Use the download manager's events to enforce application policy, including canceling downloads when they are not permitted. Verify native behavior on the deployed macOS/WebKit version.

## Direct connections

`Proxy.NoProxy = true` requests direct connections before initialization. See [NoProxy configuration and qualification](../rendering/no-proxy.md) for runtime requirements, macOS storage isolation, and release gates.
