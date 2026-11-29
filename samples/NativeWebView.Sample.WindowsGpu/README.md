# Windows GPU composition benchmark

The sample uses the Windows backend's WebView2 composition controller and captures its Windows Composition visual. By default it uses the zero-copy ANGLE/Skia path (capturing directly on ANGLE's D3D11 device and aliasing pool textures via `EGL_ANGLE_image_d3d11_texture`), falling back automatically to copying into a reusable shared D3D11 texture with keyed-mutex synchronization (`ICompositionGpuInterop`) if unavailable or when `--interop` is passed. The Avalonia button layers over the animated page and changes its label on click.

Run from the repository root on Windows 10 version 2004 or later with the WebView2 runtime and a GPU renderer that supports D3D11 texture import.

```powershell
dotnet run --project samples/NativeWebView.Sample.WindowsGpu -c Release -- 1920 1080 30
```

Add `--interop` (for example `-- 1920 1080 30 --interop`) to benchmark the shared-handle `ICompositionGpuInterop` fallback path side by side.

The arguments are capture width and height in pixels and measurement duration in seconds. With no arguments, the sample captures at 1920×1080 and reports until you close the window. Use a duration of zero for interactive overlay testing at another resolution.

The benchmark uses the same capture worker as the Windows presenter. It skips a two-second warm-up and reports capture notifications, frames dropped by the presenter, and completed Avalonia surface updates from unique capture timestamps. Screen presentation FPS requires a separate measurement. The window scales the capture to fit its viewport.

This sample measures the GPU handoff in isolation. Use the [desktop feature explorer](../../site/articles/getting-started/sample-feature-explorer.md) for the public `Composited` mode, pointer input, video testing, and runtime switching.
