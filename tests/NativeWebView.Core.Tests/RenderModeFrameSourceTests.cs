using NativeWebView.Core;
using NativeWebView.Platform.Android;
using NativeWebView.Platform.Browser;
using NativeWebView.Platform.Linux;
using NativeWebView.Platform.Windows;
using NativeWebView.Platform.iOS;
using NativeWebView.Platform.macOS;

namespace NativeWebView.Core.Tests;

public sealed class RenderModeFrameSourceTests
{
    [Fact]
    public async Task EmbeddedOnlyBackends_DoNotAdvertiseSyntheticFramesAsLiveRendering()
    {
        var matrix = new (NativeWebViewPlatform Platform, Action<NativeWebViewBackendFactory> Register)[]
        {
            (NativeWebViewPlatform.Linux, static factory => factory.UseNativeWebViewLinux()),
            (NativeWebViewPlatform.IOS, static factory => factory.UseNativeWebViewIOS()),
            (NativeWebViewPlatform.Android, static factory => factory.UseNativeWebViewAndroid()),
            (NativeWebViewPlatform.Browser, static factory => factory.UseNativeWebViewBrowser()),
        };

        foreach (var item in matrix)
        {
            var factory = new NativeWebViewBackendFactory();
            item.Register(factory);

            Assert.True(factory.TryCreateNativeWebViewBackend(item.Platform, out var backend));

            using (backend)
            {
                Assert.False(backend.Features.Supports(NativeWebViewFeature.RenderFrameCapture));
                Assert.False(backend.Features.Supports(NativeWebViewFeature.CompositedRendering));

                var frameSource = Assert.IsAssignableFrom<INativeWebViewFrameSource>(backend);
                var request = new NativeWebViewRenderFrameRequest
                {
                    PixelWidth = 320,
                    PixelHeight = 200,
                };

                foreach (var mode in new[] { NativeWebViewRenderMode.Composited, NativeWebViewRenderMode.GpuSurface, NativeWebViewRenderMode.Offscreen })
                {
                    Assert.False(frameSource.SupportsRenderMode(mode));
                    Assert.Null(await frameSource.CaptureFrameAsync(mode, request));
                }
            }
        }
    }

    [Fact]
    public void MacOSCompositedCapabilityComesFromTheNativePresenter()
    {
        var backend = new MacOSNativeWebViewBackend();
        using var webView = new NativeWebView.Controls.NativeWebView(backend);

        Assert.True(backend.Features.Supports(NativeWebViewFeature.CompositedRendering));
        Assert.False(backend.SupportsRenderMode(NativeWebViewRenderMode.Composited));
        Assert.Equal(OperatingSystem.IsMacOS(), webView.SupportsRenderMode(NativeWebViewRenderMode.Composited));
        Assert.Equal(NativeWebViewFrameTransport.None, webView.FrameTransport);
    }

    [Theory]
    [InlineData(NativeWebViewRenderMode.Embedded, NativeWebViewFeature.EmbeddedView, true)]
    [InlineData(NativeWebViewRenderMode.GpuSurface, NativeWebViewFeature.GpuSurfaceRendering, false)]
    [InlineData(NativeWebViewRenderMode.Offscreen, NativeWebViewFeature.OffscreenRendering, false)]
    [InlineData(NativeWebViewRenderMode.Composited, NativeWebViewFeature.CompositedRendering, false)]
    public async Task WindowsBackend_ReportsRenderModeSupportWithoutCompositedCapture(
        NativeWebViewRenderMode renderMode,
        NativeWebViewFeature feature,
        bool supported)
    {
        var backend = new WindowsNativeWebViewBackend();
        using var webView = new NativeWebView.Controls.NativeWebView(backend);
        var frameSource = Assert.IsAssignableFrom<INativeWebViewFrameSource>(backend);

        Assert.Equal(supported, webView.Features.Supports(feature));
        Assert.Equal(supported, webView.SupportsRenderMode(renderMode));
        Assert.Equal(supported, frameSource.SupportsRenderMode(renderMode));
        Assert.False(webView.Features.Supports(NativeWebViewFeature.RenderFrameCapture));
        Assert.True(webView.Features.Supports(NativeWebViewFeature.EmbeddedSnapshotCapture));

        var frame = await frameSource.CaptureFrameAsync(
            renderMode,
            new NativeWebViewRenderFrameRequest { PixelWidth = 300, PixelHeight = 180 });

        Assert.Null(frame);
    }
}
