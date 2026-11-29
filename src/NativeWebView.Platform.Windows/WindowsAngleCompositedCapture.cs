#if WINDOWS
using System.Diagnostics;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media;
using Avalonia.Rendering.Composition;
using Avalonia.Threading;
using NativeWebView.Core;
using Windows.Graphics;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using WinRT;
using WindowsVisual = Windows.UI.Composition.ContainerVisual;

namespace NativeWebView.Platform.Windows;

/// <summary>
/// Zero-copy Windows Graphics Capture presenter that shares ANGLE's ID3D11Device,
/// aliases WGC pool textures directly into GL via EGL_ANGLE_image_d3d11_texture,
/// and draws borrowed Skia images on Avalonia's render thread with zero per-frame GPU copies.
/// </summary>
internal sealed class WindowsAngleCompositedCapture : IAsyncDisposable
{
    // 1 displayed frame + 1 retiring frame (deferred 1 render pass so no mid-frame Flush is needed)
    // + up to 2 FIFO-queued frames (absorbs WGC/VSync phase jitter) + 1 free WGC write buffer.
    private const int BufferCount = 5;
    private const int UncappedMaxQueueDepth = 2;
    // On Windows 11 24H2+ (build 26100+), 1 ms unlocks 120/144/165/240 Hz displays without triggering the 0-value 60 Hz cap.
    private const long MinimumCaptureInterval = TimeSpan.TicksPerMillisecond;
    private const long PacingTolerance = 4 * TimeSpan.TicksPerMillisecond;
    private const long MaximumCapturePacedInterval = 20 * TimeSpan.TicksPerMillisecond;
    private static readonly long MaximumPacingTolerance = PacingTolerance * Stopwatch.Frequency / TimeSpan.TicksPerSecond;
    private static readonly long RenderLoopIdleTimeoutTicks = 250 * Stopwatch.Frequency / 1000;
    private static readonly Guid GraphicsCaptureSession5 = new("67c0ea62-1f85-5061-925a-239be0ac09cb");

    private static readonly object WakeMessage = new();

    private readonly SkiaAngleBridge _bridge;
    private readonly AngleEglD3D11Context _angleContext;
    private readonly CompositionCustomVisual _visual;
    private readonly AngleVisualHandler _handler;
    private readonly NativeWebViewRenderStatisticsTracker _statistics;
    private readonly Action<string> _reportFailure;
    private readonly Action? _framePresented;
    private readonly Action _wakeVisualAction;
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly object _frameLock = new();
    private readonly Queue<Direct3D11CaptureFrame> _pendingFrames = new(UncappedMaxQueueDepth + 1);

    private PixelSize _size;
    private IDirect3DDevice? _captureDevice;
    private GraphicsCaptureItem? _item;
    private Direct3D11CaptureFramePool? _pool;
    private GraphicsCaptureSession? _session;
    private long _lastFrameArrivalTimestamp;
    private long _presentationInterval;
    private long _lastObservedCaptureTimestamp;
    private long _observedCaptureInterval;
    private int? _frameRateLimit;
    private bool _renderLoopActive;
    private bool _shutdownSubscribed;
    private volatile bool _stopped;

    private WindowsAngleCompositedCapture(
        PixelSize size,
        SkiaAngleBridge bridge,
        AngleEglD3D11Context angleContext,
        CompositionCustomVisual visual,
        AngleVisualHandler handler,
        NativeWebViewRenderStatisticsTracker statistics,
        Action<string> reportFailure,
        Action? framePresented)
    {
        _size = size;
        _bridge = bridge;
        _angleContext = angleContext;
        _visual = visual;
        _handler = handler;
        _statistics = statistics;
        _reportFailure = reportFailure;
        _framePresented = framePresented;
        _wakeVisualAction = SendWakeMessageOnUiThread;
    }

    public CompositionCustomVisual Visual => _visual;

    public static bool IsDisabledByEnvironment() =>
        string.Equals(Environment.GetEnvironmentVariable("NATIVEWEBVIEW_WINDOWS_DISABLE_ZERO_COPY"), "1", StringComparison.Ordinal);

    /// <summary>
    /// Probes whether Avalonia's current compositor renders with ANGLE D3D11 + Skia Ganesh and, if so,
    /// returns a ready <see cref="WindowsAngleCompositedCapture"/> attached to a new <see cref="CompositionCustomVisual"/>.
    /// Returns <see langword="null"/> if the fast path is unavailable so the caller can fall back cleanly.
    /// </summary>
    public static async Task<WindowsAngleCompositedCapture?> TryCreateAndStartAsync(
        Compositor compositor,
        Avalonia.Visual owner,
        PixelSize size,
        WindowsVisual browserVisual,
        NativeWebViewRenderStatisticsTracker statistics,
        Action<string> reportFailure,
        CancellationToken cancellationToken,
        int? frameRateLimit = null,
        Action? framePresented = null)
    {
        if (IsDisabledByEnvironment())
            return null;

        var bridge = SkiaAngleBridge.TryGet();
        if (bridge is null)
            return null;

        var probeTcs = new TaskCompletionSource<AngleEglD3D11Context?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new AngleVisualHandler(bridge, probeTcs);
        var customVisual = compositor.CreateCustomVisual(handler);
        customVisual.Size = new Vector(owner.Bounds.Width, owner.Bounds.Height);
        ElementComposition.SetElementChildVisual(owner, customVisual);
        customVisual.SendHandlerMessage(WakeMessage);

        AngleEglD3D11Context? angleContext = null;
        try
        {
            using var probeTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            probeTimeout.CancelAfter(TimeSpan.FromMilliseconds(750));
            angleContext = await probeTcs.Task.WaitAsync(probeTimeout.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            angleContext = null;
        }
        catch
        {
            angleContext = null;
        }

        if (angleContext is null)
        {
            if (!probeTcs.TrySetResult(null) && probeTcs.Task.IsCompletedSuccessfully)
                probeTcs.Task.Result?.Dispose();
            if (ElementComposition.GetElementChildVisual(owner) == customVisual)
                ElementComposition.SetElementChildVisual(owner, null);
            return null;
        }

        var capture = new WindowsAngleCompositedCapture(
            size, bridge, angleContext, customVisual, handler, statistics, reportFailure, framePresented);
        handler.Attach(capture, angleContext);
        capture.SetFrameRateLimit(frameRateLimit);
        try
        {
            capture.StartCapture(browserVisual);
            return capture;
        }
        catch
        {
            await capture.DisposeAsync(expectRender: false);
            if (ElementComposition.GetElementChildVisual(owner) == customVisual)
                ElementComposition.SetElementChildVisual(owner, null);
            return null;
        }
    }

    private void StartCapture(WindowsVisual browserVisual)
    {
        _captureDevice = _angleContext.CreateCaptureDevice();
        _item = GraphicsCaptureItem.CreateFromVisual(browserVisual);
        _pool = Direct3D11CaptureFramePool.CreateFreeThreaded(
            _captureDevice,
            DirectXPixelFormat.B8G8R8A8UIntNormalized,
            BufferCount,
            new SizeInt32(_size.Width, _size.Height));
        _session = _pool.CreateCaptureSession(_item);
        _session.IsCursorCaptureEnabled = false;
        TrySetCaptureInterval(_session, MinimumCaptureInterval);
        Dispatcher.UIThread.ShutdownStarted += OnDispatcherShutdownStarted;
        _shutdownSubscribed = true;
        _item.Closed += OnCaptureClosed;
        _pool.FrameArrived += OnFrameArrived;
        _session.StartCapture();
    }

    internal void SetVisualSize(Vector logicalSize) => _visual.Size = logicalSize;

    internal void Stop() => _stopped = true;

    internal void SetFrameRateLimit(int? framesPerSecond)
    {
        if (_frameRateLimit == framesPerSecond || _stopped)
            return;

        _frameRateLimit = framesPerSecond;
        var interval = framesPerSecond is { } limit ? (TimeSpan.TicksPerSecond + limit - 1) / limit : 0;
        var trimmed = 0;
        if (interval != 0)
        {
            lock (_frameLock)
            {
                while (_pendingFrames.Count > 1)
                {
                    _pendingFrames.Dequeue().Dispose();
                    trimmed++;
                }
                _lastObservedCaptureTimestamp = 0;
                _observedCaptureInterval = 0;
            }
        }
        if (trimmed != 0)
            _statistics.MarkCompositedThrottledFrames(trimmed);
        if (Interlocked.Exchange(ref _presentationInterval, interval) != interval)
            EnsureRenderLoopAwake();
    }

    internal async Task<bool> ResizeAsync(PixelSize newSize, CancellationToken cancellationToken)
    {
        if (_stopped || _pool is null || _captureDevice is null)
            return false;

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _disposeCts.Token);
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _visual.SendHandlerMessage(new ResizeMessage(newSize, tcs));
        try
        {
            return await tcs.Task.WaitAsync(linkedCts.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }

    private bool ApplyResizeOnRenderThread(PixelSize newSize)
    {
        if (_stopped || _pool is null || _captureDevice is null)
            return false;

        lock (_frameLock)
        {
            ClearPendingFramesLocked();
            _size = newSize;
            _pool.Recreate(
                _captureDevice,
                DirectXPixelFormat.B8G8R8A8UIntNormalized,
                BufferCount,
                new SizeInt32(newSize.Width, newSize.Height));
        }
        return true;
    }

    private void ClearPendingFramesLocked()
    {
        while (_pendingFrames.Count > 0)
            _pendingFrames.Dequeue().Dispose();
    }

    private void OnFrameArrived(Direct3D11CaptureFramePool sender, object args)
    {
        if (_stopped)
            return;

        _statistics.MarkCompositedCaptureNotification();

        var replaced = 0;
        var isCapped = Volatile.Read(ref _presentationInterval) != 0;
        var maxDepth = isCapped ? 1 : UncappedMaxQueueDepth;
        var shouldWake = false;

        lock (_frameLock)
        {
            if (_stopped || _pool is null)
                return;

            var receivedAny = false;
            for (var i = 0; i < BufferCount && _pool.TryGetNextFrame() is { } frame; i++)
            {
                receivedAny = true;
                if (isCapped)
                    ObserveCaptureInterval(frame.SystemRelativeTime.Ticks);

                while (_pendingFrames.Count >= maxDepth)
                {
                    _pendingFrames.Dequeue().Dispose();
                    replaced++;
                }
                _pendingFrames.Enqueue(frame);
            }

            if (receivedAny)
            {
                _lastFrameArrivalTimestamp = Stopwatch.GetTimestamp();
                if (!_renderLoopActive)
                {
                    _renderLoopActive = true;
                    shouldWake = true;
                }
            }
        }

        if (replaced != 0)
        {
            if (isCapped)
                _statistics.MarkCompositedThrottledFrames(replaced);
            else
                _statistics.MarkCompositedDroppedFrames(replaced);
        }

        if (shouldWake)
            Dispatcher.UIThread.Post(_wakeVisualAction, DispatcherPriority.Render);
    }

    private void EnsureRenderLoopAwake()
    {
        var shouldWake = false;
        lock (_frameLock)
        {
            if (!_stopped && !_renderLoopActive)
            {
                _renderLoopActive = true;
                shouldWake = true;
            }
        }
        if (shouldWake)
            Dispatcher.UIThread.Post(_wakeVisualAction, DispatcherPriority.Render);
    }

    private void SendWakeMessageOnUiThread()
    {
        if (!_stopped)
            _visual.SendHandlerMessage(WakeMessage);
    }

    private bool TryPeekPendingFrameInfo(out TimeSpan timestamp)
    {
        lock (_frameLock)
        {
            if (_pendingFrames.Count > 0)
            {
                timestamp = _pendingFrames.Peek().SystemRelativeTime;
                return true;
            }
            timestamp = default;
            return false;
        }
    }

    private Direct3D11CaptureFrame? DequeuePendingFrame(out PixelSize expectedSize)
    {
        lock (_frameLock)
        {
            expectedSize = _size;
            return _pendingFrames.Count > 0 ? _pendingFrames.Dequeue() : null;
        }
    }

    private bool TryGoIdleIfNoPendingWork()
    {
        lock (_frameLock)
        {
            if (_pendingFrames.Count > 0)
                return false;

            if (Stopwatch.GetTimestamp() - _lastFrameArrivalTimestamp < RenderLoopIdleTimeoutTicks)
                return false;

            _renderLoopActive = false;
            return true;
        }
    }

    private void ObserveCaptureInterval(long timestamp)
    {
        if (timestamp <= _lastObservedCaptureTimestamp)
            return;

        var previous = _lastObservedCaptureTimestamp;
        _lastObservedCaptureTimestamp = timestamp;
        if (previous == 0)
            return;

        var sample = timestamp - previous;
        if (_observedCaptureInterval == 0)
            _observedCaptureInterval = sample;
        else
        {
            var boundedSample = Math.Min(sample, _observedCaptureInterval * 4);
            _observedCaptureInterval += (boundedSample - _observedCaptureInterval) / 8;
        }
    }

    private void ResetObservedCaptureInterval()
    {
        lock (_frameLock)
        {
            _lastObservedCaptureTimestamp = 0;
            _observedCaptureInterval = 0;
        }
    }

    private long ReadObservedCaptureInterval()
    {
        lock (_frameLock)
            return _observedCaptureInterval;
    }

    private void OnCaptureClosed(GraphicsCaptureItem sender, object args) => NotifyFailure("The browser capture session closed.");

    private void NotifyFailure(string message)
    {
        if (_stopped)
            return;

        Dispatcher.UIThread.Post(() =>
        {
            if (!_stopped)
                _reportFailure(message);
        });
    }

    private void OnDispatcherShutdownStarted(object? sender, EventArgs args) => _handler.AbortPendingShutdown();

    private void NotifyFramePresented()
    {
        _statistics.MarkCompositedFrame();
        if (_framePresented is not null)
        {
            if (Dispatcher.UIThread.CheckAccess())
                _framePresented();
            else
                Dispatcher.UIThread.Post(_framePresented, DispatcherPriority.Render);
        }
    }

    private static long GetPeriod(long interval) => interval * Stopwatch.Frequency / TimeSpan.TicksPerSecond;

    private static unsafe bool TrySetCaptureInterval(GraphicsCaptureSession session, long interval)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 26100))
            return false;

        var nativeSession = ((IWinRTObject)session).NativeObject;
        var result = Marshal.QueryInterface(nativeSession.ThisPtr, in GraphicsCaptureSession5, out var versionedSession);
        GC.KeepAlive(nativeSession);
        if (result != 0)
            return false;

        try
        {
            var setInterval = (delegate* unmanaged[Stdcall]<nint, long, int>)(*(nint**)versionedSession)[7];
            return setInterval(versionedSession, interval) == 0;
        }
        finally
        {
            Marshal.Release(versionedSession);
        }
    }

    public ValueTask DisposeAsync() => DisposeAsync(expectRender: true);

    internal async ValueTask DisposeAsync(bool expectRender)
    {
        _stopped = true;
        _disposeCts.Cancel();
        try
        {
            if (_item is not null)
                _item.Closed -= OnCaptureClosed;
            if (_pool is not null)
                _pool.FrameArrived -= OnFrameArrived;

            lock (_frameLock)
            {
                ClearPendingFramesLocked();
                _renderLoopActive = false;
            }

            // Ask the render thread to destroy GL textures and EGLImages while its EGL context is current
            // (or defer them cleanly when the visual is hidden so hiding/tab switches never stall).
            var shutdownTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _visual.SendHandlerMessage(new ShutdownMessage(shutdownTcs, expectRender));
            try
            {
                await shutdownTcs.Task.WaitAsync(TimeSpan.FromMilliseconds(250));
            }
            catch (TimeoutException)
            {
                // Visual may already be detached or compositor stopped; release resources below.
            }
            catch (OperationCanceledException)
            {
            }
            _handler.ForceCleanupAfterDetach();
        }
        finally
        {
            if (_shutdownSubscribed)
            {
                _shutdownSubscribed = false;
                Dispatcher.UIThread.ShutdownStarted -= OnDispatcherShutdownStarted;
            }

            _session?.Dispose();
            _session = null;
            _pool?.Dispose();
            _pool = null;
            (_captureDevice as IDisposable)?.Dispose();
            _captureDevice = null;
            _angleContext.Dispose();
            _disposeCts.Dispose();
        }
    }

    private sealed class ResizeMessage(PixelSize newSize, TaskCompletionSource<bool> completion)
    {
        public PixelSize NewSize { get; } = newSize;
        public TaskCompletionSource<bool> Completion { get; } = completion;
    }

    private sealed class ShutdownMessage(TaskCompletionSource completion, bool expectRender)
    {
        public TaskCompletionSource Completion { get; } = completion;
        public bool ExpectRender { get; } = expectRender;
    }

    private sealed class AngleVisualHandler(SkiaAngleBridge bridge, TaskCompletionSource<AngleEglD3D11Context?> probeTcs)
        : CompositionCustomVisualHandler
    {
        private readonly object _handlerLock = new();
        private readonly List<AngleEglD3D11Context.AliasedGlTexture> _aliasCache = [];
        private readonly List<AngleEglD3D11Context.AliasedGlTexture> _retiredAliases = [];

        private WindowsAngleCompositedCapture? _owner;
        private AngleEglD3D11Context? _angleContext;
        private Direct3D11CaptureFrame? _incomingFrame;
        private Direct3D11CaptureFrame? _currentFrame;
        private Direct3D11CaptureFrame? _retiringFrame;
        private nint _currentTexturePtr;
        private int _currentTextureWidth;
        private int _currentTextureHeight;
        private int _currentContentWidth;
        private int _currentContentHeight;
        private IDisposable? _currentImage;
        private IDisposable? _opacityPaint;
        private byte _opacityPaintAlpha;
        private TaskCompletionSource? _pendingShutdownTcs;
        private bool _retireCacheOnNextPromotion;
        private bool _probed;
        private bool _shutDown;

        // Render-thread pacing state (mirrors WindowsCompositedCapture pacing semantics).
        private TimeSpan? _lastPresentedTimestamp;
        private long _nextSubmission;
        private long _nextCaptureTime;
        private long _lastSubmission;
        private long _lastPresentation;
        private long _lastInterval;
        private bool _presentationDelayed;

        public void Attach(WindowsAngleCompositedCapture owner, AngleEglD3D11Context angleContext)
        {
            _owner = owner;
            _angleContext = angleContext;
        }

        public void AbortPendingShutdown() =>
            Interlocked.Exchange(ref _pendingShutdownTcs, null)?.TrySetResult();

        public void ForceCleanupAfterDetach()
        {
            lock (_handlerLock)
            {
                _shutDown = true;
                DisposeFramesAndImagesLocked();
                _opacityPaint?.Dispose();
                _opacityPaint = null;

                if (_angleContext is { } ctx)
                {
                    DestroyAliasesLocked(ctx, _aliasCache, contextIsCurrent: false);
                    DestroyAliasesLocked(ctx, _retiredAliases, contextIsCurrent: false);
                }
            }
            AbortPendingShutdown();
        }

        private void DisposeFramesAndImagesLocked()
        {
            _incomingFrame?.Dispose();
            _incomingFrame = null;
            _currentFrame?.Dispose();
            _currentFrame = null;
            _retiringFrame?.Dispose();
            _retiringFrame = null;
            _currentImage?.Dispose();
            _currentImage = null;
            _currentTexturePtr = 0;
        }

        public override void OnMessage(object message)
        {
            if (message is ShutdownMessage shutdown)
            {
                var needsRenderCleanup = false;
                lock (_handlerLock)
                {
                    _shutDown = true;
                    DisposeFramesAndImagesLocked();

                    var hasAliases = _aliasCache.Count != 0 || _retiredAliases.Count != 0;
                    if (!hasAliases)
                    {
                        _opacityPaint?.Dispose();
                        _opacityPaint = null;
                    }
                    else if (_angleContext is { } ctx && ctx.IsCurrentContext())
                    {
                        DestroyAliasesLocked(ctx, _aliasCache, contextIsCurrent: true);
                        DestroyAliasesLocked(ctx, _retiredAliases, contextIsCurrent: true);
                        _opacityPaint?.Dispose();
                        _opacityPaint = null;
                    }
                    else if (!shutdown.ExpectRender)
                    {
                        if (_angleContext is { } hiddenCtx)
                        {
                            DestroyAliasesLocked(hiddenCtx, _aliasCache, contextIsCurrent: false);
                            DestroyAliasesLocked(hiddenCtx, _retiredAliases, contextIsCurrent: false);
                        }
                        _opacityPaint?.Dispose();
                        _opacityPaint = null;
                    }
                    else
                    {
                        _pendingShutdownTcs = shutdown.Completion;
                        needsRenderCleanup = true;
                    }
                }

                if (needsRenderCleanup)
                    Invalidate();
                else
                    shutdown.Completion.TrySetResult();
                return;
            }

            if (message is ResizeMessage resize)
            {
                var owner = _owner;
                if (owner is null || _shutDown)
                {
                    resize.Completion.TrySetResult(false);
                    return;
                }

                try
                {
                    bool applied;
                    lock (_handlerLock)
                    {
                        if (_shutDown)
                        {
                            resize.Completion.TrySetResult(false);
                            return;
                        }
                        _incomingFrame?.Dispose();
                        _incomingFrame = null;
                        _retiringFrame?.Dispose();
                        _retiringFrame = null;
                        _lastPresentedTimestamp = null;
                        applied = owner.ApplyResizeOnRenderThread(resize.NewSize);
                        if (applied)
                            _retireCacheOnNextPromotion = true;
                    }
                    resize.Completion.TrySetResult(applied);
                    if (applied)
                        RegisterForNextAnimationFrameUpdate();
                }
                catch (Exception ex)
                {
                    resize.Completion.TrySetException(ex);
                }
                return;
            }

            if (ReferenceEquals(message, WakeMessage))
            {
                if (!_probed)
                {
                    Invalidate();
                    return;
                }
                if (!_shutDown)
                {
                    PumpPendingFrameOnRenderThread();
                    RegisterForNextAnimationFrameUpdate();
                }
            }
        }

        public override void OnAnimationFrameUpdate()
        {
            if (_shutDown || _owner is not { } owner || owner._stopped)
                return;

            lock (_handlerLock)
            {
                if (_shutDown)
                    return;
                // The previous frame has already been rendered and flushed by Avalonia; release its retired WGC buffer promptly.
                if (_retiringFrame is not null)
                {
                    _retiringFrame.Dispose();
                    _retiringFrame = null;
                }
            }

            PumpPendingFrameOnRenderThread();

            if (_incomingFrame is null && owner.TryGoIdleIfNoPendingWork())
                return;

            RegisterForNextAnimationFrameUpdate();
        }

        private void PumpPendingFrameOnRenderThread()
        {
            var owner = _owner;
            if (owner is null || _shutDown || owner._stopped)
                return;

            var interval = Volatile.Read(ref owner._presentationInterval);
            if (interval == 0 && _lastInterval != 0)
            {
                owner.ResetObservedCaptureInterval();
                _lastInterval = 0;
                _presentationDelayed = false;
            }

            if (!owner.TryPeekPendingFrameInfo(out var candidateTs))
                return;

            if (interval != 0)
            {
                var now = Stopwatch.GetTimestamp();
                var period = GetPeriod(interval);
                var minimumSpacing = 3 * period / 4;
                var tolerance = Math.Min(period - minimumSpacing, MaximumPacingTolerance);
                var observedCapture = owner.ReadObservedCaptureInterval();
                var nearCaptureRate = observedCapture >= interval - interval / 3;
                var followCaptureCadence = interval <= MaximumCapturePacedInterval && nearCaptureRate && !_presentationDelayed;
                var deadline = 0L;
                if (interval == _lastInterval)
                {
                    var scheduled = nearCaptureRate ? _nextSubmission - tolerance : _nextSubmission;
                    var spacingStart = _presentationDelayed ? _lastPresentation : _lastSubmission;
                    deadline = Math.Max(scheduled, spacingStart + minimumSpacing);
                }

                if (interval == _lastInterval && followCaptureCadence &&
                    observedCapture >= interval - interval / 16 &&
                    candidateTs.Ticks >= _nextCaptureTime - interval / 24)
                    deadline = 0;

                if (deadline > now)
                    return;

                var frame = owner.DequeuePendingFrame(out var expectedSize);
                if (frame is null)
                    return;

                if (!AcceptIncomingFrame(frame, expectedSize, isCapped: true))
                    return;

                var scheduledAt = interval == _lastInterval ? _nextSubmission : now;
                _nextSubmission = Math.Max(scheduledAt + period, now + minimumSpacing);
                var capturedAt = frame.SystemRelativeTime.Ticks;
                var scheduledCapture = interval == _lastInterval ? _nextCaptureTime : capturedAt;
                _nextCaptureTime = Math.Max(scheduledCapture + interval, capturedAt + interval - interval / 4);
                _lastSubmission = now;
                _lastInterval = interval;
                Invalidate();
                return;
            }

            var uncappedFrame = owner.DequeuePendingFrame(out var uncappedExpectedSize);
            if (uncappedFrame is null)
                return;

            if (AcceptIncomingFrame(uncappedFrame, uncappedExpectedSize, isCapped: false))
                Invalidate();
        }

        private bool AcceptIncomingFrame(Direct3D11CaptureFrame frame, PixelSize expectedSize, bool isCapped)
        {
            var contentSize = frame.ContentSize;
            var timestamp = frame.SystemRelativeTime;
            var droppedPrevious = false;
            lock (_handlerLock)
            {
                if (_shutDown)
                {
                    frame.Dispose();
                    return false;
                }

                if (contentSize.Width != expectedSize.Width || contentSize.Height != expectedSize.Height ||
                    timestamp == _lastPresentedTimestamp)
                {
                    frame.Dispose();
                    _owner!._statistics.MarkCompositedDroppedFrames(1);
                    return false;
                }

                if (_incomingFrame is not null)
                {
                    _incomingFrame.Dispose();
                    droppedPrevious = true;
                }

                _incomingFrame = frame;
            }

            if (droppedPrevious)
            {
                if (isCapped)
                    _owner!._statistics.MarkCompositedThrottledFrames(1);
                else
                    _owner!._statistics.MarkCompositedDroppedFrames(1);
            }
            return true;
        }

        public override void OnRender(ImmediateDrawingContext drawingContext)
        {
            if (!_probed)
            {
                _probed = true;
                AngleEglD3D11Context? probed = null;
                try
                {
                    if (bridge.TryLease(drawingContext, out var probeLease))
                    {
                        using (probeLease)
                            probed = AngleEglD3D11Context.TryCreateFromCurrentContext();
                    }
                }
                catch
                {
                    probed = null;
                }
                if (!probeTcs.TrySetResult(probed))
                    probed?.Dispose();
                return;
            }

            string? failureMessage = null;
            var presentedFrame = false;
            WindowsAngleCompositedCapture? owner;

            lock (_handlerLock)
            {
                if (_shutDown)
                {
                    if (_angleContext is { } shutCtx && bridge.TryLease(drawingContext, out var shutLease))
                    {
                        using (shutLease)
                        {
                            shutCtx.DrainOrphanedResources();
                            DestroyAliasesLocked(shutCtx, _aliasCache, contextIsCurrent: true);
                            DestroyAliasesLocked(shutCtx, _retiredAliases, contextIsCurrent: true);
                        }
                    }
                    _opacityPaint?.Dispose();
                    _opacityPaint = null;
                    AbortPendingShutdown();
                    return;
                }

                owner = _owner;
                var angleContext = _angleContext;
                if (owner is null || angleContext is null || owner._stopped)
                    return;

                // Promote incoming frame if present.
                Direct3D11CaptureFrame? previousDisplayedFrame = null;
                var promotedNewFrame = false;
                if (_incomingFrame is { } incoming)
                {
                    _incomingFrame = null;
                    if (AngleEglD3D11Context.TryExtractD3D11Texture(incoming.Surface, out var texPtr, out var texW, out var texH))
                    {
                        // Retire cached aliases on pool recreation or texture dimension changes.
                        if (_retireCacheOnNextPromotion ||
                            (_currentTextureWidth != 0 && (_currentTextureWidth != texW || _currentTextureHeight != texH)))
                        {
                            _retireCacheOnNextPromotion = false;
                            _retiredAliases.AddRange(_aliasCache);
                            _aliasCache.Clear();
                        }

                        previousDisplayedFrame = _currentFrame;
                        _currentFrame = incoming;
                        _currentTexturePtr = texPtr;
                        _currentTextureWidth = texW;
                        _currentTextureHeight = texH;
                        var cs = incoming.ContentSize;
                        _currentContentWidth = Math.Min(cs.Width, texW);
                        _currentContentHeight = Math.Min(cs.Height, texH);
                        _lastPresentedTimestamp = incoming.SystemRelativeTime;
                        _currentImage?.Dispose();
                        _currentImage = null;
                        promotedNewFrame = true;
                        // Release the temporary QueryInterface ref (the cache adds its own ref when aliasing,
                        // and _currentFrame keeps the pool texture alive).
                        Marshal.Release(texPtr);
                    }
                    else
                    {
                        incoming.Dispose();
                        owner._statistics.MarkCompositedDroppedFrames(1);
                    }
                }
                else if (_retiringFrame is not null)
                {
                    _retiringFrame.Dispose();
                    _retiringFrame = null;
                }

                if (_currentFrame is null || _currentTexturePtr == 0 || _currentContentWidth <= 0 || _currentContentHeight <= 0)
                {
                    previousDisplayedFrame?.Dispose();
                    return;
                }

                if (!bridge.TryLease(drawingContext, out var lease))
                {
                    previousDisplayedFrame?.Dispose();
                    failureMessage = "Skia OpenGL lease is unavailable.";
                }
                else
                {
                    try
                    {
                        using (lease)
                        {
                            if (!angleContext.IsCurrentContext())
                            {
                                previousDisplayedFrame?.Dispose();
                                failureMessage = "ANGLE EGL context changed.";
                            }
                            else
                            {
                                angleContext.DrainOrphanedResources();
                                if (_retiredAliases.Count != 0)
                                    DestroyAliasesLocked(angleContext, _retiredAliases, contextIsCurrent: true);

                                var alias = FindOrCreateAlias(angleContext, lease.GrContext, _currentTexturePtr, _currentTextureWidth, _currentTextureHeight);
                                if (alias is null)
                                {
                                    previousDisplayedFrame?.Dispose();
                                    failureMessage = "Failed to alias D3D11 capture texture into ANGLE.";
                                }
                                else
                                {
                                    _currentImage ??= bridge.CreateBorrowedImage(lease.GrContext, alias.BackendTexture);
                                    if (_currentImage is null)
                                    {
                                        previousDisplayedFrame?.Dispose();
                                        failureMessage = "Failed to wrap ANGLE texture as a Skia image.";
                                    }
                                    else
                                    {
                                        object? paint = null;
                                        if (lease.CurrentOpacity < 1.0)
                                        {
                                            var alpha = (byte)Math.Clamp((int)Math.Round(lease.CurrentOpacity * 255.0), 0, 255);
                                            if (_opacityPaint is null)
                                            {
                                                _opacityPaint = bridge.CreateAlphaPaint(alpha);
                                                _opacityPaintAlpha = alpha;
                                            }
                                            else if (_opacityPaintAlpha != alpha)
                                            {
                                                bridge.SetPaintAlpha(_opacityPaint, alpha);
                                                _opacityPaintAlpha = alpha;
                                            }
                                            paint = _opacityPaint;
                                        }

                                        var dstWidth = (float)EffectiveSize.X;
                                        var dstHeight = (float)EffectiveSize.Y;
                                        if (dstWidth > 0f && dstHeight > 0f)
                                        {
                                            bridge.DrawImageLinear(
                                                lease.SkCanvas,
                                                _currentImage,
                                                _currentContentWidth,
                                                _currentContentHeight,
                                                dstWidth,
                                                dstHeight,
                                                paint);
                                        }

                                        if (promotedNewFrame)
                                        {
                                            // Defer releasing the previously displayed WGC frame until the next frame tick
                                            // so Avalonia's end-of-frame flush & swap completes without a mid-frame glFlush stall.
                                            _retiringFrame?.Dispose();
                                            _retiringFrame = previousDisplayedFrame;

                                            var interval = Volatile.Read(ref owner._presentationInterval);
                                            if (interval != 0)
                                            {
                                                var completedAt = Stopwatch.GetTimestamp();
                                                var period = GetPeriod(interval);
                                                var minimum = 3 * period / 4;
                                                var pacingTolerance = Math.Min(period - minimum, MaximumPacingTolerance);
                                                var missedCadence = interval == _lastInterval && _lastPresentation != 0 &&
                                                    completedAt - _lastPresentation >= period + period / 2;
                                                _lastPresentation = completedAt;
                                                _presentationDelayed = _lastPresentation - _lastSubmission >= period + pacingTolerance || missedCadence;
                                                if (_lastPresentation - _lastSubmission >= 2 * period)
                                                    _nextSubmission = _lastPresentation + period;
                                            }

                                            presentedFrame = true;
                                        }
                                    }
                                }
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        previousDisplayedFrame?.Dispose();
                        failureMessage = $"ANGLE/Skia render failed: {ex.Message}";
                    }
                }
            }

            if (failureMessage is not null)
                owner.NotifyFailure(failureMessage);
            else if (presentedFrame)
                owner.NotifyFramePresented();
        }

        private AngleEglD3D11Context.AliasedGlTexture? FindOrCreateAlias(
            AngleEglD3D11Context angleContext, object grContext, nint d3dTexture, int width, int height)
        {
            for (var i = 0; i < _aliasCache.Count; i++)
            {
                var cached = _aliasCache[i];
                if (cached.D3DTexture == d3dTexture && cached.Width == width && cached.Height == height)
                    return cached;
            }

            // Cap cache size to prevent unbounded retention if WGC ever reallocates pool buffers unexpectedly.
            if (_aliasCache.Count >= BufferCount * 2)
                DestroyAliasesLocked(angleContext, _aliasCache, contextIsCurrent: true);

            var created = angleContext.CreateAliasedTexture(d3dTexture, width, height, bridge, grContext);
            if (created is not null)
                _aliasCache.Add(created);
            return created;
        }

        private static void DestroyAliasesLocked(
            AngleEglD3D11Context angleContext, List<AngleEglD3D11Context.AliasedGlTexture> aliases, bool contextIsCurrent)
        {
            for (var i = 0; i < aliases.Count; i++)
                angleContext.DestroyAliasedTexture(aliases[i], contextIsCurrent);
            aliases.Clear();
        }
    }
}
#endif
