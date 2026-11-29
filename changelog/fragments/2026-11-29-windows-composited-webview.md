[Added] Added GPU-composited Windows WebView2 rendering (`NativeWebViewRenderMode.Composited`) with an automatic zero-copy ANGLE/Skia texture-sharing fast path and automatic fallback to Avalonia `ICompositionGpuInterop` shared D3D11 textures.
[Changed] Added optional `CompositedFrameRateLimit` pacing (uncapped native refresh rate by default, 1 ms minimum capture interval on Windows 11 build 26100+), in-place capture pool resizing, and `NativeWebView.Sample.WindowsGpu` throughput benchmarking (`--interop` for side-by-side comparison).
[Packaging] Bumped NativeWebView packages to 12.2.0.1.
