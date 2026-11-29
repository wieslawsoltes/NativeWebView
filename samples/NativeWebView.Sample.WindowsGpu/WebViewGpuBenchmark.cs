using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform;
using Avalonia.Rendering.Composition;
using Avalonia.Threading;
using Microsoft.Web.WebView2.Core;
using NativeWebView.Core;
using NativeWebView.Platform.Windows;
using Windows.Graphics.Capture;
using Windows.System;
using WinRT;
using WindowsCompositor = Windows.UI.Composition.Compositor;
using WindowsContainerVisual = Windows.UI.Composition.ContainerVisual;

namespace NativeWebView.Sample.WindowsGpu;

internal sealed class WebViewGpuBenchmark(
    Window window, Control viewport, Program.BenchmarkSettings settings, Action<string> report) : IAsyncDisposable
{
    private const string Page = """
        <!doctype html>
        <meta charset="utf-8">
        <style>
            html,body { margin:0; height:100%; overflow:hidden; color:white; background:#0b1324; }
            .track { position:absolute; inset:5% 0; background:repeating-linear-gradient(90deg,#152945 0 2px,transparent 2px 10%); }
            .marker { width:12%; height:100%; background:linear-gradient(#a5f3fc,#2563eb); will-change:transform; }
            #frame { position:absolute; inset:auto 0 3% 0; text-align:center; font:32px monospace; }
        </style>
        <div class="track"><div class="marker"></div></div><output id="frame"></output>
        <script>
            const marker = document.querySelector('.marker');
            const label = document.querySelector('#frame');
            let frame = 0;
            function draw(time) {
                marker.style.transform = `translateX(${(time % 2000) / 2000 * innerWidth * 0.88}px)`;
                label.textContent = `WebView2 animation frame ${++frame}`;
                requestAnimationFrame(draw);
            }
            requestAnimationFrame(draw);
        </script>
        """;

    private readonly TaskCompletionSource<int> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _firstFrame = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Stopwatch _clock = new();
    private readonly NativeWebViewRenderStatisticsTracker _statistics = new();
    private DispatcherQueueController? _dispatcherQueueController;
    private WindowsCompositor? _windowsCompositor;
    private WindowsContainerVisual? _captureVisual;
    private WindowsNativeWebViewBackend? _backend;
    private D3D11CaptureDevice? _d3d;
    private WindowsCompositedCapture? _capture;
    private WindowsAngleCompositedCapture? _angleCapture;
    private CompositionDrawingSurface? _surface;
    private CompositionSurfaceVisual? _visual;
    private DispatcherTimer? _reportTimer;
    private TimeSpan _lastReport;
    private long _lastReportedCaptures;
    private long _lastReportedDroppedFrames;
    private long _lastReportedFrames;
    private long _initialFrames;
    private bool _stopping;

    public Task<int> Completion => _completion.Task;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (!GraphicsCaptureSession.IsSupported())
            throw new NotSupportedException("Windows Graphics Capture is unavailable in this session.");

        var visual = ElementComposition.GetElementVisual(viewport) ?? throw new InvalidOperationException("Avalonia visual is not attached.");
        var compositor = visual.Compositor;
        var interop = await compositor.TryGetCompositionGpuInterop();
        cancellationToken.ThrowIfCancellationRequested();
        if (interop?.DeviceLuid is not { Length: sizeof(long) } luid ||
            D3D11CaptureDevice.TryGetSupportedHandleType(interop) is null)
            throw new NotSupportedException("Avalonia's current renderer does not expose D3D11 texture interop.");

        if (DispatcherQueue.GetForCurrentThread() is null)
            _dispatcherQueueController = CreateCurrentThreadDispatcherQueue();
        _windowsCompositor = new WindowsCompositor();
        _captureVisual = _windowsCompositor.CreateContainerVisual();
        _captureVisual.Size = new Vector2(settings.Width, settings.Height);
        var hwnd = window.TryGetPlatformHandle()?.Handle ?? throw new InvalidOperationException("Window handle is unavailable.");
        _backend = new WindowsNativeWebViewBackend();
        _backend.CoreWebView2EnvironmentRequested += (_, args) =>
            args.Options.UserDataFolder = Path.Combine(Path.GetTempPath(), "NativeWebView.WindowsGpu");
        // WebView2's .NET COM setter expects an RCW, while the Windows SDK projects ContainerVisual via CsWinRT.
        var rootVisual = Marshal.GetObjectForIUnknown(((IWinRTObject)_captureVisual).NativeObject.ThisPtr);
        var webView = await _backend.InitializeCompositionAsync(hwnd, rootVisual,
            new System.Drawing.Size(settings.Width, settings.Height), cancellationToken);

        var navigation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        webView.NavigationCompleted += OnNavigationCompleted;
        var browser = webView.Environment.BrowserVersionString;
        try
        {
            webView.NavigateToString(Page);
            var pixelSize = new PixelSize(settings.Width, settings.Height);
            if (!settings.UseInteropFallback)
            {
                _angleCapture = await WindowsAngleCompositedCapture.TryCreateAndStartAsync(
                    compositor,
                    viewport,
                    pixelSize,
                    _captureVisual,
                    _statistics,
                    message => Fail(new InvalidOperationException(message)),
                    cancellationToken,
                    framePresented: () => _firstFrame.TrySetResult());
            }

            if (_angleCapture is not null)
            {
                viewport.SizeChanged += OnViewportSizeChanged;
                report($"WebView2 {browser} on ANGLE/Skia zero-copy (adapter {Convert.ToHexString(luid)}), {settings.Width}×{settings.Height} capture.");
            }
            else
            {
                _d3d = new D3D11CaptureDevice(luid);
                _surface = compositor.CreateDrawingSurface();
                _visual = compositor.CreateSurfaceVisual();
                _visual.Surface = _surface;
                ResizeVisual();
                ElementComposition.SetElementChildVisual(viewport, _visual);
                viewport.SizeChanged += OnViewportSizeChanged;
                report($"WebView2 {browser} on D3D11 shared-handle interop (adapter {Convert.ToHexString(luid)}), {settings.Width}×{settings.Height} capture.");
                _capture = new WindowsCompositedCapture(pixelSize, _surface, _d3d, _statistics,
                    message => Fail(new InvalidOperationException(message)), () => _firstFrame.TrySetResult());
                await _capture.StartAsync(_captureVisual, interop, cancellationToken);
            }
            await navigation.Task.WaitAsync(TimeSpan.FromSeconds(15), cancellationToken);
        }
        finally
        {
            webView.NavigationCompleted -= OnNavigationCompleted;
        }

        await _firstFrame.Task.WaitAsync(TimeSpan.FromSeconds(15), cancellationToken);
        await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken);
        var statistics = _statistics.CreateSnapshot();
        _lastReportedCaptures = statistics.CompositedCaptureNotificationCount;
        _lastReportedDroppedFrames = statistics.CompositedDroppedFrameCount;
        _initialFrames = _lastReportedFrames = statistics.CompositedSurfaceUpdateCount;
        _clock.Start();
        _reportTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _reportTimer.Tick += OnReportTimer;
        _reportTimer.Start();

        void OnNavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs args)
        {
            if (args.IsSuccess)
                navigation.TrySetResult();
            else
                navigation.TrySetException(new InvalidOperationException($"Benchmark page navigation failed: {args.WebErrorStatus}."));
        }
    }

    private void OnViewportSizeChanged(object? sender, SizeChangedEventArgs args) => ResizeVisual();

    private void ResizeVisual()
    {
        var size = new Avalonia.Vector(viewport.Bounds.Width, viewport.Bounds.Height);
        if (_visual is not null)
            _visual.Size = size;
        _angleCapture?.SetVisualSize(size);
    }

    private void Fail(Exception error)
    {
        if (_stopping)
            return;
        _stopping = true;
        _firstFrame.TrySetException(error);
        _completion.TrySetException(error);
    }

    private void OnReportTimer(object? sender, EventArgs args)
    {
        var elapsed = _clock.Elapsed;
        var interval = (elapsed - _lastReport).TotalSeconds;
        var statistics = _statistics.CreateSnapshot();
        var captures = statistics.CompositedCaptureNotificationCount;
        var droppedFrames = statistics.CompositedDroppedFrameCount;
        var frames = statistics.CompositedSurfaceUpdateCount;
        var captureRate = (captures - _lastReportedCaptures) / interval;
        var droppedFrameRate = (droppedFrames - _lastReportedDroppedFrames) / interval;
        var updateRate = (frames - _lastReportedFrames) / interval;
        report(FormattableString.Invariant($"{captureRate:F1} capture notifications/s, {droppedFrameRate:F1} dropped by presenter/s, {updateRate:F1} compositor updates/s"));
        _lastReport = elapsed;
        _lastReportedCaptures = captures;
        _lastReportedDroppedFrames = droppedFrames;
        _lastReportedFrames = frames;
        if (settings.Seconds > 0 && elapsed.TotalSeconds >= settings.Seconds)
        {
            var average = (frames - _initialFrames) / elapsed.TotalSeconds;
            report(FormattableString.Invariant($"Mean over {elapsed.TotalSeconds:F1} s: {average:F1} compositor updates/s"));
            _completion.TrySetResult(0);
        }
    }

    public async ValueTask DisposeAsync()
    {
        _stopping = true;
        _reportTimer?.Stop();
        viewport.SizeChanged -= OnViewportSizeChanged;
        try
        {
            if (_angleCapture is not null)
                await _angleCapture.DisposeAsync();
            if (_capture is not null)
                await _capture.DisposeAsync();
        }
        finally
        {
            try
            {
                using var compositor = _windowsCompositor;
                using var captureVisual = _captureVisual;
                using var device = _d3d;
                using var surface = _surface;
                using var backend = _backend;
                ElementComposition.SetElementChildVisual(viewport, null);
            }
            finally
            {
                if (_dispatcherQueueController is not null)
                    await _dispatcherQueueController.ShutdownQueueAsync();
            }
        }
    }

    private static DispatcherQueueController CreateCurrentThreadDispatcherQueue()
    {
        // DQTYPE_THREAD_CURRENT. Its existing STA determines the apartment.
        var options = new DispatcherQueueOptions(12, 2, 0);
        D3D11CaptureDevice.Check(CreateDispatcherQueueController(options, out var abi), "Create Windows dispatcher queue");
        try
        {
            return MarshalInspectable<DispatcherQueueController>.FromAbi(abi);
        }
        finally
        {
            Marshal.Release(abi);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct DispatcherQueueOptions(int Size, int ThreadType, int ApartmentType);

    [DllImport("CoreMessaging.dll", ExactSpelling = true)]
    private static extern int CreateDispatcherQueueController(DispatcherQueueOptions options, out nint controller);
}
