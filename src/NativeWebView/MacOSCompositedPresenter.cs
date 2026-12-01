using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Rendering.Composition;
using Avalonia.Threading;
using Avalonia.VisualTree;
using NativeWebView.Core;

namespace NativeWebView.Controls;

/// <summary>
/// Pure adaptive capture pacing and idle backoff state machine for macOS Composited mode.
/// Keeps video/animation at full cadence (respecting CompositedFrameRateLimit) while stepping down
/// polling frequency on static pages and waking immediately on user input, navigation, or pixel changes.
/// </summary>
internal sealed class MacOSCapturePacer
{
    internal const int IdleGraceFrames = 10;
    internal const int MildIdleFrames = 20;
    internal const int ModerateIdleFrames = 35;

    internal static readonly TimeSpan MildIdleInterval = TimeSpan.FromMilliseconds(33);
    internal static readonly TimeSpan ModerateIdleInterval = TimeSpan.FromMilliseconds(66);
    internal static readonly TimeSpan DeepIdleInterval = TimeSpan.FromMilliseconds(100);

    private int _unchangedStreak;
    private bool _hasLastFrame;
    private ulong _lastContentHash;
    private int _lastWidth;
    private int _lastHeight;
    private bool _lastIsBgra;

    public int UnchangedStreak => _unchangedStreak;

    public void NotifyActivity()
    {
        _unchangedStreak = 0;
    }

    public void ResetFrameState()
    {
        _unchangedStreak = 0;
        _hasLastFrame = false;
        _lastContentHash = 0;
        _lastWidth = 0;
        _lastHeight = 0;
        _lastIsBgra = false;
    }

    /// <summary>
    /// Records the exact pixel-change result for a captured frame.
    /// Returns <see langword="true"/> if the frame should be presented; <see langword="false"/> if unchanged.
    /// </summary>
    public bool ObserveFrameChanged(bool changed)
    {
        if (!changed && _hasLastFrame)
        {
            if (_unchangedStreak < int.MaxValue)
                _unchangedStreak++;
            return false;
        }

        _hasLastFrame = true;
        _unchangedStreak = 0;
        return true;
    }

    /// <summary>
    /// Evaluates whether the captured frame changed visually compared to the previously presented frame.
    /// Returns <see langword="true"/> if the frame should be presented; <see langword="false"/> if it is identical
    /// and can be skipped without invalidating Avalonia.
    /// </summary>
    public bool ObserveFrame(ulong contentHash, int width, int height, bool isBgra)
    {
        if (_hasLastFrame &&
            contentHash != 0 &&
            contentHash == _lastContentHash &&
            width == _lastWidth &&
            height == _lastHeight &&
            isBgra == _lastIsBgra)
        {
            if (_unchangedStreak < int.MaxValue)
                _unchangedStreak++;
            return false;
        }

        _hasLastFrame = true;
        _lastContentHash = contentHash;
        _lastWidth = width;
        _lastHeight = height;
        _lastIsBgra = isBgra;
        _unchangedStreak = 0;
        return true;
    }

    /// <summary>
    /// Computes the delay before starting the next snapshot capture given the elapsed time of the previous
    /// capture and the optional <see cref="NativeWebView.CompositedFrameRateLimit"/>.
    /// </summary>
    public TimeSpan ComputeNextDelay(int? frameRateLimit, TimeSpan captureDuration)
    {
        var baseInterval = frameRateLimit is { } limit && limit > 0
            ? TimeSpan.FromTicks(TimeSpan.TicksPerSecond / limit)
            : TimeSpan.Zero;

        var idleFloor = _unchangedStreak switch
        {
            <= IdleGraceFrames => TimeSpan.Zero,
            <= MildIdleFrames => MildIdleInterval,
            <= ModerateIdleFrames => ModerateIdleInterval,
            _ => DeepIdleInterval,
        };

        var targetInterval = baseInterval > idleFloor ? baseInterval : idleFloor;
        if (targetInterval <= TimeSpan.Zero)
            return TimeSpan.Zero;

        var remaining = targetInterval - captureDuration;
        return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
    }
}

/// <summary>
/// GPU-composited macOS presenter for <see cref="NativeWebView"/>.
/// Defaults to hardware WindowServer underlay compositing (positioning <c>WKWebView</c> at
/// <c>alphaValue = 1.0</c> below Avalonia's transparent <c>CAMetalLayer</c>/<c>CAOpenGLLayer</c>
/// with an <c>SKBlendMode.Clear</c>/<c>DstOut</c> punch-hole and public <c>NSEvent</c> local-monitor
/// input routing) for full native 60/120 Hz 4K/HDR video, scrolling, and razor-sharp Retina text with
/// hardware-blended Avalonia overlays on top. Automatically falls back to zero-copy Metal
/// (<c>MTLBuffer</c> -> linear <c>MTLTexture</c>) / OpenGL texture snapshots for non-translation
/// <c>RenderTransform</c> (rotation/skew/scale), explicit <c>CompositedFrameRateLimit</c>, overlapping
/// underlays, or when <c>NATIVEWEBVIEW_MACOS_DISABLE_UNDERLAY=1</c> is set, and to <c>CpuBitmap</c>
/// in software rendering.
/// </summary>
internal sealed class MacOSCompositedPresenter : INativeWebViewCompositedPresenter
{
    private static readonly object WakeMessage = new();
    private static readonly object FrameReadyMessage = new();
    private static readonly object RequestVsyncMessage = new();
    private static readonly object ClearFramesMessage = new();
    private static readonly TimeSpan VsyncFallbackTimeout = TimeSpan.FromMilliseconds(50);
    private static readonly TimeSpan CommitSyncTimeout = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan EffectHandoffTimeout = TimeSpan.FromSeconds(2);
    private const double MinBlurRadiusForReducedSnapshot = 2d;
    private const int MaxProbeTimeouts = 3;

    private readonly NativeWebView _owner;
    private readonly TopLevel _topLevel;
    private readonly List<Visual> _visibilityAncestors = [];
    private readonly Dictionary<Visual, Transform> _subscribedTransforms = [];
    private readonly Action _applyUpdatesAction;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly MacOSCapturePacer _pacer = new();

    private MacOSSkiaBridge? _bridge;
    private CompositionCustomVisual? _visual;
    private MacOSVisualHandler? _handler;
    private MacOSMetalGpuContext? _metalContext;
    private MacOSOpenGlGpuContext? _openGlContext;
    private MacOSUnderlayHost? _underlayHost;
    private readonly object _wakeLock = new();
    private CancellationTokenSource? _captureLoopCts;
    private CancellationTokenSource? _idleWakeCts;
    private Task _captureLoopTask = Task.CompletedTask;
    private Rect? _effectiveViewport;
    private Size _lastLayoutBounds;
    private Size _lastClientSize;
    private Point? _lastTopLevelOrigin;
    private nint _lastPresentedCfData;
    private nint _lastPresentedDataPtr;
    private long _lastPresentedDataLength;
    private int _lastPresentedWidth;
    private int _lastPresentedHeight;
    private int _lastPresentedBytesPerRow;
    private bool _lastPresentedIsBgra;
    private int _lastDiffOffset;

    private bool _probed;
    private int _probeTimeoutCount;
    private bool _gpuSupported;
    private bool _gpuActive;
    private bool _underlayActive;
    private bool _underlayUnavailable;
    private EffectHandoff? _effectHandoff;
    private bool _releasingEffects;
    private bool _snapshotPresentationActive;
    private bool _waitingForVisibleUnderlayWindow;
    private bool _fallbackNotified;
    private bool _updatePending;
    private bool _updateRunning;
    private int _resourcesDisposed;
    private volatile bool _disposed;

    public MacOSCompositedPresenter(NativeWebView owner)
    {
        _owner = owner ?? throw new ArgumentNullException(nameof(owner));
        _topLevel = TopLevel.GetTopLevel(owner)
            ?? throw new InvalidOperationException("WebView has no top-level window.");
        _applyUpdatesAction = () => _ = ApplyUpdatesAsync();
        _lastClientSize = _topLevel.ClientSize;

        _topLevel.ScalingChanged += OnScalingChanged;
        _topLevel.PropertyChanged += OnTopLevelPropertyChanged;
        for (Visual? visual = owner; visual is not null; visual = visual.GetVisualParent())
        {
            visual.PropertyChanged += OnAncestorPropertyChanged;
            _visibilityAncestors.Add(visual);
            UpdateTransformSubscription(visual);
        }

        owner.EffectiveViewportChanged += OnEffectiveViewportChanged;
        owner.LayoutUpdated += OnLayoutUpdated;
        owner.PointerPressed += OnActivityInput;
        owner.PointerMoved += OnActivityInput;
        owner.PointerWheelChanged += OnActivityInput;
        owner.KeyDown += OnActivityInput;
        owner.NavigationStarted += OnActivityEvent;
        owner.NavigationCompleted += OnActivityEvent;
        owner.ZoomFactorChanged += OnActivityEvent;
    }

    public static bool IsDisabledByEnvironment() =>
        string.Equals(Environment.GetEnvironmentVariable("NATIVEWEBVIEW_MACOS_DISABLE_GPU_COMPOSITION"), "1", StringComparison.Ordinal);

    public static bool IsUnderlayDisabledByEnvironment() =>
        string.Equals(Environment.GetEnvironmentVariable("NATIVEWEBVIEW_MACOS_DISABLE_UNDERLAY"), "1", StringComparison.Ordinal);

    public bool IsUsingHardwareUnderlay => !_disposed && _underlayActive && IsComposited;

    /// <summary>
    /// Returns true while GPU composition is supported (or before probing completes) so NativeWebView
    /// does not fall back prematurely during initial attachment.
    /// </summary>
    public bool IsSupported => !_disposed && !IsDisabledByEnvironment() && (!_probed || _gpuSupported);

    /// <summary>
    /// Returns true when the macOS GPU presenter is actively rendering into Avalonia's composition tree.
    /// </summary>
    public bool IsComposited =>
        !_disposed &&
        _gpuActive &&
        _owner.RenderMode == NativeWebViewRenderMode.Composited &&
        !_owner.IsMacOsCompositedPassthroughActive;

    public void Update()
    {
        if (_disposed)
            return;

        _updatePending = true;
        if (!_updateRunning)
        {
            _updateRunning = true;
            Dispatcher.UIThread.Post(_applyUpdatesAction);
        }
    }

    internal void UpdateInputEnabled() => _underlayHost?.SetInputEnabled(_owner.IsEffectivelyEnabled);

    public void NotifyActivity()
    {
        if (_underlayActive && !_snapshotPresentationActive)
            return;

        _pacer.NotifyActivity();
        CancelIdleDelay();
    }

    private async Task ApplyUpdatesAsync()
    {
        try
        {
            while (_updatePending && !_disposed)
            {
                _updatePending = false;
                await ApplyUpdateAsync();
            }
        }
        catch (OperationCanceledException) when (_disposed)
        {
        }
        catch
        {
            MarkGpuUnavailable();
        }
        finally
        {
            _updateRunning = false;
            if (_disposed)
                await DisposeResourcesAsync();
            else if (_updatePending)
                Update();
        }
    }

    private async Task ApplyUpdateAsync()
    {
        if (_disposed)
            return;

        var wantsComposited = _owner.RenderMode == NativeWebViewRenderMode.Composited &&
                              !_owner.IsMacOsCompositedPassthroughActive &&
                              !IsDisabledByEnvironment();

        if (!wantsComposited)
        {
            await DeactivateGpuPresentationAsync();
            return;
        }

        if (!_probed)
        {
            if (!CanRenderProbe())
                return;

            await ProbeGpuAsync();
            if (_disposed || !_probed)
                return;
        }

        if (!_gpuSupported)
        {
            await DeactivateGpuPresentationAsync();
            if (!_fallbackNotified)
            {
                _fallbackNotified = true;
                _owner.OnMacOSCompositedPresenterFallback();
            }
            return;
        }

        if (_visual is not null)
        {
            _visual.Size = new Vector(_owner.Bounds.Width, _owner.Bounds.Height);
            if (ElementComposition.GetElementChildVisual(_owner) != _visual)
                ElementComposition.SetElementChildVisual(_owner, _visual);
        }

        if (!_gpuActive)
        {
            _gpuActive = true;
            _owner.InvalidateVisual();
        }

        if (ShouldUseHardwareUnderlay() && EnsureUnderlayHostCreated() && _underlayHost is { } underlay)
        {
            var canActivateWithoutOverlap = !CanCapture() ||
                _owner.TranslatePoint(new Point(0d, 0d), _topLevel) is not { } origin ||
                !underlay.WouldOverlapActiveSibling(origin, _owner.Bounds.Size, _effectiveViewport);

            if (canActivateWithoutOverlap)
            {
                var restoringFromSnapshots = _snapshotPresentationActive;
                // WebKit can leave the live layer blank when it is reparented into an occluded window.
                _waitingForVisibleUnderlayWindow = restoringFromSnapshots && underlay.IsWindowOccluded;
                if (!_waitingForVisibleUnderlayWindow)
                {
                    // Keep the last snapshot visible until the render thread has applied any effect removal.
                    if (restoringFromSnapshots && _visual is { } visual)
                    {
                        try
                        {
                            using var commitTimeout = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
                            commitTimeout.CancelAfter(CommitSyncTimeout);
                            await visual.Compositor.RequestCommitAsync().WaitAsync(commitTimeout.Token);
                        }
                        catch when (!_disposed)
                        {
                            // Best-effort commit barrier; proceed rather than stalling updates or poisoning GPU mode.
                        }
                    }
                    if (_disposed)
                        return;
                    if (!ShouldUseHardwareUnderlay())
                    {
                        _updatePending = true;
                        return;
                    }

                    await StopCaptureLoopAsync();
                    if (_disposed)
                        return;

                    // Re-check the mode and underlay requirements after stopping the capture loop.
                    if (_owner.RenderMode != NativeWebViewRenderMode.Composited ||
                        _owner.IsMacOsCompositedPassthroughActive ||
                        IsDisabledByEnvironment())
                    {
                        await DeactivateGpuPresentationAsync();
                        return;
                    }

                    _waitingForVisibleUnderlayWindow = restoringFromSnapshots && underlay.IsWindowOccluded;
                    if (!_waitingForVisibleUnderlayWindow && ShouldUseHardwareUnderlay() &&
                        TrySyncUnderlayLayout(presentSnapshots: false, suppressInvalidate: restoringFromSnapshots))
                    {
                        _snapshotPresentationActive = false;
                        _pacer.ResetFrameState();
                        ReleaseLastPresentedReference();
                        _handler?.DiscardPendingSnapshot();
                        // ClearFramesMessage invalidates on the render thread when exiting snapshots.
                        _visual?.SendHandlerMessage(ClearFramesMessage);
                        return;
                    }
                }
            }
            else
            {
                _waitingForVisibleUnderlayWindow = false;
            }
        }
        else
        {
            _waitingForVisibleUnderlayWindow = false;
        }

        // Keep WKWebView visible below Avalonia while an effect composites its snapshots.
        // Reparenting into the hidden native attachment pauses WebKit animation and throttles capture.
        if (!_underlayActive || !CanCapture() || !CanPositionUnderlay() ||
            (!HasAncestorEffect() && !_waitingForVisibleUnderlayWindow) ||
            !TrySyncUnderlayLayout(presentSnapshots: true))
        {
            DeactivateUnderlay();
            _handler?.SetUnderlayHoleActive(false);
        }

        if (!CanCapture())
        {
            await StopCaptureLoopAsync();
            return;
        }

        EnsureCaptureLoopRunning();
    }

    private bool ShouldUseHardwareUnderlay() => CanPositionUnderlay() && !HasAncestorEffect();

    private bool CanPositionUnderlay() =>
        !_disposed &&
        !_underlayUnavailable &&
        !IsUnderlayDisabledByEnvironment() &&
        _owner.CompositedFrameRateLimit is null &&
        !HasNonTranslationTransform();

    internal static bool IsNonTranslationLinearTransform(Matrix matrix) =>
        Math.Abs(matrix.M12) > 1e-4 ||
        Math.Abs(matrix.M21) > 1e-4 ||
        Math.Abs(matrix.M11 - 1d) > 1e-4 ||
        Math.Abs(matrix.M22 - 1d) > 1e-4;

    private bool HasNonTranslationTransform()
    {
        foreach (var visual in _visibilityAncestors)
        {
            if (visual.RenderTransform is { } transform && IsNonTranslationLinearTransform(transform.Value))
            {
                return true;
            }
        }

        return false;
    }

    private bool HasAncestorEffect()
    {
        if (_effectHandoff is not null)
            return true;

        // An effect's intermediate surface cannot see WKWebView below the window content.
        foreach (var visual in _visibilityAncestors)
            if (visual.Effect is not null)
                return true;
        return false;
    }

    private bool EnsureUnderlayHostCreated()
    {
        if (_underlayHost is not null)
            return true;

        if (_topLevel.TryGetPlatformHandle() is not { HandleDescriptor: "NSWindow", Handle: var windowHandle } ||
            windowHandle == IntPtr.Zero)
        {
            return false;
        }

        _underlayHost = MacOSUnderlayHost.TryCreate(
            windowHandle,
            IsPointTargetingOwner,
            () => _owner.IsActiveInstancePresenter && _owner.MacOSHost is { IsDisposed: false } host
                ? host.ViewHandle
                : IntPtr.Zero,
            () => _topLevel.ClientSize.Height,
            NotifyActivity);

        if (_underlayHost is null)
        {
            _underlayUnavailable = true;
            return false;
        }

        UpdateInputEnabled();
        return true;
    }

    private bool SyncUnderlayLayoutImmediate(bool forceInvalidate = false) =>
        !_snapshotPresentationActive && ShouldUseHardwareUnderlay() &&
        TrySyncUnderlayLayout(presentSnapshots: false, forceInvalidate: forceInvalidate);

    private bool TrySyncUnderlayLayout(bool presentSnapshots, bool forceInvalidate = false, bool suppressInvalidate = false)
    {
        if (_disposed ||
            _underlayHost is null ||
            !_owner.IsActiveInstancePresenter ||
            _owner.MacOSHost is not { IsDisposed: false } host ||
            _owner.RenderMode != NativeWebViewRenderMode.Composited ||
            _owner.IsMacOsCompositedPassthroughActive)
        {
            return false;
        }

        var isVisible = CanCapture();
        var origin = _owner.TranslatePoint(new Point(0d, 0d), _topLevel);
        if (origin is null)
            isVisible = false;

        if (!_underlayHost.UpdateLayout(
                host,
                origin ?? default,
                _owner.Bounds.Size,
                _topLevel.ClientSize.Height,
                _effectiveViewport,
                isVisible,
                out var visualStateChanged))
        {
            return false;
        }

        var wasActive = _underlayActive;
        _underlayActive = true;
        if (_visual is not null)
            _visual.Size = new Vector(_owner.Bounds.Width, _owner.Bounds.Height);

        var holeChanged = _handler?.SetUnderlayHoleActive(
            isVisible && !presentSnapshots,
            untilSnapshot: isVisible && presentSnapshots && _effectHandoff is not null) == true;
        if (!suppressInvalidate && (forceInvalidate || visualStateChanged || holeChanged || !wasActive))
            _visual?.SendHandlerMessage(FrameReadyMessage);
        return true;
    }

    private void DeactivateUnderlay()
    {
        ReleaseEffectHandoff();
        if (!_underlayActive && _underlayHost is null)
            return;

        _underlayActive = false;
        _handler?.SetUnderlayHoleActive(false);
        var host = _owner.IsActiveInstancePresenter && _owner.MacOSHost is { IsDisposed: false } activeHost
            ? activeHost
            : null;
        _underlayHost?.Deactivate(host, showRestoredView: _owner.IsEffectivelyVisible);
        if (host is not null && !_disposed)
            _owner.RequestRestoredNativeControlPosition();
    }

    private bool IsPointTargetingOwner(Point avaloniaPoint)
    {
        if (_disposed || (!_underlayActive && _underlayHost is not { IsActive: true }) || !CanCapture())
            return false;

        if (_topLevel.InputHitTest(avaloniaPoint) is not Visual hitVisual)
            return false;

        for (Visual? current = hitVisual; current is not null; current = current.GetVisualParent())
        {
            if (ReferenceEquals(current, _owner))
                return true;
        }

        return false;
    }

    private bool CanRenderProbe() =>
        !_disposed &&
        _owner.IsEffectivelyVisible &&
        _topLevel is not Window { WindowState: WindowState.Minimized } &&
        _owner.Bounds.Width > 0 &&
        _owner.Bounds.Height > 0 &&
        HasVisibleOpacity() &&
        HasVisibleViewport();

    private async Task ProbeGpuAsync()
    {
        _probed = true;
        if (IsDisabledByEnvironment())
        {
            _gpuSupported = false;
            return;
        }

        var bridge = MacOSSkiaBridge.TryGet();
        if (bridge is null)
        {
            _gpuSupported = false;
            return;
        }

        if (ElementComposition.GetElementVisual(_owner) is not { } elementVisual)
        {
            // Composition visual may not yet be committed on the first layout pass; retry later.
            _probed = false;
            return;
        }

        byte[]? preferredDeviceLuid = null;
        try
        {
            using var interopTimeout = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            interopTimeout.CancelAfter(TimeSpan.FromMilliseconds(250));
            var interop = await elementVisual.Compositor.TryGetCompositionGpuInterop().AsTask().WaitAsync(interopTimeout.Token);
            preferredDeviceLuid = interop?.DeviceLuid;
        }
        catch
        {
            // DeviceLuid lookup is best-effort; Metal falls back to MTLCreateSystemDefaultDevice().
        }

        if (_disposed)
            return;

        var probeTcs = new TaskCompletionSource<ProbeResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new MacOSVisualHandler(bridge, preferredDeviceLuid, probeTcs);
        var customVisual = elementVisual.Compositor.CreateCustomVisual(handler);
        customVisual.Size = new Vector(Math.Max(1, _owner.Bounds.Width), Math.Max(1, _owner.Bounds.Height));
        ElementComposition.SetElementChildVisual(_owner, customVisual);
        customVisual.SendHandlerMessage(WakeMessage);

        var probeCompleted = false;
        ProbeResult result = default;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            timeout.CancelAfter(TimeSpan.FromMilliseconds(750));
            result = await probeTcs.Task.WaitAsync(timeout.Token);
            probeCompleted = true;
        }
        catch
        {
            result = default;
        }

        if (_disposed)
        {
            if (!probeTcs.TrySetResult(default) && probeTcs.Task.IsCompletedSuccessfully)
                probeTcs.Task.Result.Dispose();
            result.Dispose();
            if (ElementComposition.GetElementChildVisual(_owner) == customVisual)
                ElementComposition.SetElementChildVisual(_owner, null);
            return;
        }

        if (!probeCompleted)
        {
            if (!probeTcs.TrySetResult(default) && probeTcs.Task.IsCompletedSuccessfully)
                probeTcs.Task.Result.Dispose();
            result.Dispose();
            if (ElementComposition.GetElementChildVisual(_owner) == customVisual)
                ElementComposition.SetElementChildVisual(_owner, null);

            _probeTimeoutCount++;
            if (_probeTimeoutCount < MaxProbeTimeouts)
            {
                // Render pass did not execute before timeout (e.g., cold startup or occluded window).
                // Allow a subsequent retry rather than permanently poisoning to CpuBitmap.
                _probed = false;
                ScheduleProbeRetry();
            }
            else
            {
                _gpuSupported = false;
            }

            return;
        }

        if (result.Backend == MacOSSkiaBackend.None ||
            (result.Backend == MacOSSkiaBackend.Metal && result.MetalContext is null) ||
            (result.Backend == MacOSSkiaBackend.OpenGL && result.OpenGlContext is null))
        {
            if (!probeTcs.TrySetResult(default) && probeTcs.Task.IsCompletedSuccessfully)
                probeTcs.Task.Result.Dispose();
            result.Dispose();
            if (ElementComposition.GetElementChildVisual(_owner) == customVisual)
                ElementComposition.SetElementChildVisual(_owner, null);
            _gpuSupported = false;
            return;
        }

        _bridge = bridge;
        _handler = handler;
        _visual = customVisual;
        _metalContext = result.MetalContext;
        _openGlContext = result.OpenGlContext;
        handler.Attach(this, _metalContext, _openGlContext);
        _gpuSupported = true;
    }

    private void ScheduleProbeRetry()
    {
        var token = _lifetime.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(250, token).ConfigureAwait(false);
                if (!_disposed && !_probed)
                    Dispatcher.UIThread.Post(Update);
            }
            catch (OperationCanceledException)
            {
            }
        });
    }

    private bool CanCapture() =>
        !_disposed &&
        _gpuActive &&
        _owner.RenderMode == NativeWebViewRenderMode.Composited &&
        !_owner.IsMacOsCompositedPassthroughActive &&
        _owner.IsActiveInstancePresenter &&
        _owner.MacOSHost is { IsDisposed: false } &&
        _owner.IsEffectivelyVisible &&
        _topLevel is not Window { WindowState: WindowState.Minimized } &&
        _owner.Bounds.Width > 0 &&
        _owner.Bounds.Height > 0 &&
        HasVisibleOpacity() &&
        HasVisibleViewport();

    private bool HasVisibleOpacity()
    {
        for (var i = 0; i < _visibilityAncestors.Count; i++)
        {
            if (_visibilityAncestors[i].Opacity <= 0)
                return false;
        }

        return true;
    }

    private bool HasVisibleViewport() =>
        _effectiveViewport is not { } viewport ||
        (viewport.Width > 0 && viewport.Height > 0 && viewport.Intersects(new Rect(_owner.Bounds.Size)));

    private void EnsureCaptureLoopRunning()
    {
        _snapshotPresentationActive = true;
        if (_captureLoopCts is not null &&
            !_captureLoopCts.IsCancellationRequested &&
            !_captureLoopTask.IsCompleted)
        {
            NotifyActivity();
            return;
        }

        var staleCts = Interlocked.Exchange(ref _captureLoopCts, null);
        staleCts?.Dispose();

        _pacer.ResetFrameState();
        ReleaseLastPresentedReference();
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _captureLoopCts = cts;
        _captureLoopTask = RunCaptureLoopAsync(cts, cts.Token);
    }

    private async Task StopCaptureLoopAsync()
    {
        var cts = Interlocked.Exchange(ref _captureLoopCts, null);
        if (cts is not null)
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        CancelIdleDelay();

        var loopTask = _captureLoopTask;
        _captureLoopTask = Task.CompletedTask;
        if (!loopTask.IsCompleted)
        {
            try
            {
                await loopTask;
            }
            catch (OperationCanceledException)
            {
            }
            catch
            {
            }
        }

        cts?.Dispose();
    }

    private async Task DeactivateGpuPresentationAsync()
    {
        _snapshotPresentationActive = false;
        _waitingForVisibleUnderlayWindow = false;
        DeactivateUnderlay();
        await StopCaptureLoopAsync();
        _pacer.ResetFrameState();
        ReleaseLastPresentedReference();

        var wasActive = _gpuActive;
        _gpuActive = false;

        _handler?.DiscardPendingSnapshot();
        _visual?.SendHandlerMessage(ClearFramesMessage);

        if (_visual is not null && ElementComposition.GetElementChildVisual(_owner) == _visual)
            ElementComposition.SetElementChildVisual(_owner, null);

        if (wasActive)
            _owner.InvalidateVisual();
    }

    private async Task RunCaptureLoopAsync(CancellationTokenSource loopCts, CancellationToken cancellationToken)
    {
        try
        {
            await RunCaptureLoopCoreAsync(cancellationToken).ConfigureAwait(true);
        }
        finally
        {
            if (ReferenceEquals(Interlocked.CompareExchange(ref _captureLoopCts, null, loopCts), loopCts))
                loopCts.Dispose();
        }
    }

    private async Task RunCaptureLoopCoreAsync(CancellationToken cancellationToken)
    {
        var consecutiveNulls = 0;

        while (!cancellationToken.IsCancellationRequested && CanCapture())
        {
            if (_waitingForVisibleUnderlayWindow)
            {
                if (_underlayHost is { IsWindowOccluded: true })
                {
                    // Avoid capturing invisible WebKit snapshots while the window is fully occluded.
                    await DelayWithWakeAsync(TimeSpan.FromMilliseconds(100), cancellationToken).ConfigureAwait(true);
                    continue;
                }

                _waitingForVisibleUnderlayWindow = false;
                Update();
                break;
            }

            var host = _owner.MacOSHost;
            if (host is null || host.IsDisposed)
                break;

            var uncapped = _owner.CompositedFrameRateLimit is null;
            Task? vsyncTask = null;
            if (uncapped && _pacer.UnchangedStreak <= MacOSCapturePacer.IdleGraceFrames &&
                _handler is { } vsyncHandler && _visual is { } vsyncVisual)
            {
                // Arm a single-shot VSync barrier before starting capture so fast snapshots (~5 ms)
                // wait for the next display refresh (60/120 Hz) rather than oversampling at 180+ Hz,
                // while slower snapshots (>16 ms) proceed immediately without skipping a frame.
                vsyncTask = vsyncHandler.ArmNextVsync();
                vsyncVisual.SendHandlerMessage(RequestVsyncMessage);
            }

            var startedTimestamp = Stopwatch.GetTimestamp();
            MacOSRawSnapshot? snapshot = null;
            try
            {
                snapshot = await host.CaptureRawSnapshotAsync(cancellationToken, GetSnapshotWidthInPoints()).ConfigureAwait(true);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch
            {
                snapshot = null;
            }

            if (cancellationToken.IsCancellationRequested || !CanCapture())
            {
                snapshot?.Dispose();
                break;
            }

            var elapsed = Stopwatch.GetElapsedTime(startedTimestamp);

            if (snapshot is null)
            {
                consecutiveNulls++;
                var retryDelay = consecutiveNulls < 5
                    ? TimeSpan.FromMilliseconds(33)
                    : TimeSpan.FromMilliseconds(100);
                await DelayWithWakeAsync(retryDelay, cancellationToken).ConfigureAwait(true);
                continue;
            }

            consecutiveNulls = 0;
            _owner.RenderStatisticsTracker.MarkCompositedCaptureNotification();

            var pixelChanged = MacOSRawSnapshot.HasPixelDifference(
                _lastPresentedDataPtr,
                _lastPresentedDataLength,
                _lastPresentedWidth,
                _lastPresentedHeight,
                _lastPresentedBytesPerRow,
                _lastPresentedIsBgra,
                snapshot.DataPointer,
                snapshot.DataLength,
                snapshot.PixelWidth,
                snapshot.PixelHeight,
                snapshot.BytesPerRow,
                snapshot.IsBgra,
                ref _lastDiffOffset);

            var visualChanged = _pacer.ObserveFrameChanged(pixelChanged);

            var droppedPreviousFrame = false;
            if (visualChanged)
            {
                var retainedCompareRef = snapshot.TryRetainCfData();
                var handler = _handler;
                var visual = _visual;
                if (handler is not null && visual is not null)
                {
                    if (handler.SubmitSnapshot(snapshot, out var droppedPrevious))
                    {
                        droppedPreviousFrame = droppedPrevious;
                        ReplaceLastPresentedReference(
                            retainedCompareRef,
                            snapshot.DataPointer,
                            snapshot.DataLength,
                            snapshot.PixelWidth,
                            snapshot.PixelHeight,
                            snapshot.BytesPerRow,
                            snapshot.IsBgra);
                        if (droppedPrevious)
                            _owner.RenderStatisticsTracker.MarkCompositedDroppedFrames(1);
                        visual.SendHandlerMessage(FrameReadyMessage);
                    }
                    else
                    {
                        if (retainedCompareRef != 0)
                            MacOSGpuNative.CFRelease(retainedCompareRef);
                        snapshot.Dispose();
                    }
                }
                else
                {
                    if (retainedCompareRef != 0)
                        MacOSGpuNative.CFRelease(retainedCompareRef);
                    snapshot.Dispose();
                }
            }
            else
            {
                snapshot.Dispose();
            }

            // If we just woke up from idle backoff without an armed VSync barrier, arm one now so we
            // don't submit a second frame before Avalonia renders this one.
            if (visualChanged && uncapped && vsyncTask is null &&
                _handler is { } postVsyncHandler && _visual is { } postVsyncVisual)
            {
                vsyncTask = postVsyncHandler.ArmNextVsync();
                postVsyncVisual.SendHandlerMessage(RequestVsyncMessage);
            }

            if (droppedPreviousFrame && uncapped &&
                vsyncTask is { IsCompleted: true } &&
                _handler is { } busyHandler &&
                _visual is { } busyVisual)
            {
                // The render thread had not yet consumed the previous frame when this one arrived;
                // wait one VSync to avoid outrunning Avalonia's compositor.
                vsyncTask = busyHandler.ArmNextVsync();
                busyVisual.SendHandlerMessage(RequestVsyncMessage);
            }

            var nextDelay = _pacer.ComputeNextDelay(_owner.CompositedFrameRateLimit, elapsed);
            if (nextDelay > TimeSpan.Zero)
            {
                await DelayWithWakeAsync(nextDelay, cancellationToken).ConfigureAwait(true);
            }
            else if (!visualChanged && _pacer.UnchangedStreak == 1 && uncapped)
            {
                // Phase-nudge: if our VSync snapshot landed just before WebKit's commit, wait 4 ms
                // instead of skipping an entire 16.67 ms refresh so we re-lock onto WebKit's cadence.
                await DelayWithWakeAsync(TimeSpan.FromMilliseconds(4), cancellationToken).ConfigureAwait(true);
            }
            else if (vsyncTask is not null)
            {
                if (!vsyncTask.IsCompleted)
                {
                    try
                    {
                        using var vsyncTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                        vsyncTimeoutCts.CancelAfter(VsyncFallbackTimeout);
                        await vsyncTask.WaitAsync(vsyncTimeoutCts.Token).ConfigureAwait(true);
                    }
                    catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                    {
                        // VSync fallback timeout elapsed; continue capturing.
                    }
                }
            }
            else
            {
                // Yield briefly so AppKit/Avalonia UI input events are never starved.
                await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Background);
            }
        }
    }

    internal static double ComputeBlurredSnapshotWidthInPoints(double controlWidthInPoints, double renderScaling)
    {
        if (!double.IsFinite(controlWidthInPoints) || controlWidthInPoints <= 0d ||
            !double.IsFinite(renderScaling) || renderScaling <= 1d)
        {
            return 0d;
        }

        var reduced = Math.Ceiling(controlWidthInPoints / renderScaling);
        // Round up to a multiple of 4 points (without exceeding controlWidthInPoints) so pixel row stride
        // stays 16-byte aligned for Metal zero-copy linear textures.
        var aligned = Math.Ceiling(reduced / 4d) * 4d;
        return Math.Max(1d, Math.Min(aligned, Math.Ceiling(controlWidthInPoints)));
    }

    private double GetSnapshotWidthInPoints()
    {
        // Blurred pixels do not need a full Retina readback. Keep the first handoff frame and
        // effects that preserve detail at native resolution.
        if (_effectHandoff is not null)
            return 0d;

        var scale = _topLevel.RenderScaling;
        if (scale <= 1d)
            return 0d;

        foreach (var visual in _visibilityAncestors)
            if (visual.Effect is IBlurEffect { Radius: >= MinBlurRadiusForReducedSnapshot })
                return ComputeBlurredSnapshotWidthInPoints(_owner.Bounds.Width, scale);

        return 0d;
    }

    private async Task DelayWithWakeAsync(TimeSpan delay, CancellationToken cancellationToken)
    {
        using var wakeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var token = wakeCts.Token;
        lock (_wakeLock)
        {
            _idleWakeCts = wakeCts;
        }

        try
        {
            await Task.Delay(delay, token).ConfigureAwait(true);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // Woken early by user input, navigation, or resize.
        }
        finally
        {
            lock (_wakeLock)
            {
                if (ReferenceEquals(_idleWakeCts, wakeCts))
                    _idleWakeCts = null;
            }
        }
    }

    private void ReplaceLastPresentedReference(
        nint cfData,
        nint dataPtr,
        long dataLength,
        int width,
        int height,
        int bytesPerRow,
        bool isBgra)
    {
        var previous = Interlocked.Exchange(ref _lastPresentedCfData, cfData);
        if (previous != 0)
            MacOSGpuNative.CFRelease(previous);

        _lastPresentedDataPtr = cfData != 0 ? dataPtr : 0;
        _lastPresentedDataLength = cfData != 0 ? dataLength : 0;
        _lastPresentedWidth = cfData != 0 ? width : 0;
        _lastPresentedHeight = cfData != 0 ? height : 0;
        _lastPresentedBytesPerRow = cfData != 0 ? bytesPerRow : 0;
        _lastPresentedIsBgra = isBgra;
    }

    private void ReleaseLastPresentedReference()
    {
        var previous = Interlocked.Exchange(ref _lastPresentedCfData, 0);
        if (previous != 0)
            MacOSGpuNative.CFRelease(previous);

        _lastPresentedDataPtr = 0;
        _lastPresentedDataLength = 0;
        _lastPresentedWidth = 0;
        _lastPresentedHeight = 0;
        _lastPresentedBytesPerRow = 0;
        _lastDiffOffset = 0;
    }

    private void CancelIdleDelay()
    {
        CancellationTokenSource? wakeCts;
        lock (_wakeLock)
        {
            wakeCts = _idleWakeCts;
            _idleWakeCts = null;
        }

        if (wakeCts is null)
            return;

        try
        {
            wakeCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private void MarkGpuUnavailable()
    {
        DeactivateUnderlay();
        _gpuSupported = false;
        _gpuActive = false;
        if (_visual is not null && ElementComposition.GetElementChildVisual(_owner) == _visual)
            ElementComposition.SetElementChildVisual(_owner, null);
        if (!_fallbackNotified)
        {
            _fallbackNotified = true;
            _owner.OnMacOSCompositedPresenterFallback();
        }
    }

    private void NotifyRenderFailure(string message)
    {
        if (_disposed)
            return;

        Dispatcher.UIThread.Post(() =>
        {
            if (!_disposed)
            {
                _owner.ReportCompositionStatus(message);
                MarkGpuUnavailable();
            }
        });
    }

    private void NotifyFramePresented()
    {
        _owner.RenderStatisticsTracker.MarkCompositedFrame();
        if (Volatile.Read(ref _effectHandoff) is { } handoff && handoff.TryMarkSnapshotDrawn())
            Dispatcher.UIThread.Post(() => CompleteEffectHandoff(handoff), DispatcherPriority.Render);
    }

    private void DeferEffectUntilSnapshot(Visual visual)
    {
        if (_releasingEffects || !_underlayActive || !CanCapture() || !CanPositionUnderlay() ||
            (_snapshotPresentationActive && _effectHandoff is null))
            return;

        var handoff = _effectHandoff;
        if (handoff is null)
        {
            handoff = new EffectHandoff();
            Volatile.Write(ref _effectHandoff, handoff);
            handoff.Timeout = DispatcherTimer.RunOnce(() => CompleteEffectHandoff(handoff), EffectHandoffTimeout);
        }

        if (handoff.HeldEffects.TryAdd(visual, null))
        {
            // The native hole must remain in the window's drawing surface until a snapshot can
            // replace it. The animation-priority value preserves the original style or binding.
            var hold = visual.SetValue(Visual.EffectProperty, null, BindingPriority.Animation);
            if (ReferenceEquals(_effectHandoff, handoff))
                handoff.HeldEffects[visual] = hold;
            else
                hold?.Dispose();
        }
    }

    private void CompleteEffectHandoff(EffectHandoff handoff)
    {
        if (!ReferenceEquals(_effectHandoff, handoff))
            return;

        ReleaseEffectHandoff();
        Update();
    }

    private void ReleaseEffectHandoff()
    {
        if (Interlocked.Exchange(ref _effectHandoff, null) is not { } handoff)
            return;

        handoff.Timeout?.Dispose();
        _releasingEffects = true;
        try
        {
            foreach (var hold in handoff.HeldEffects.Values)
                hold?.Dispose();
        }
        finally
        {
            _releasingEffects = false;
        }
    }

    private void OnScalingChanged(object? sender, EventArgs e)
    {
        if (_underlayActive)
            SyncUnderlayLayoutImmediate();
        NotifyActivity();
        Update();
    }

    private void OnTopLevelPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == Window.WindowStateProperty ||
            e.Property == TopLevel.ClientSizeProperty)
        {
            _lastClientSize = _topLevel.ClientSize;
            if (_underlayActive && SyncUnderlayLayoutImmediate() && e.Property == TopLevel.ClientSizeProperty)
                return;

            NotifyActivity();
            Update();
        }
    }

    private void UpdateTransformSubscription(Visual visual)
    {
        if (_subscribedTransforms.TryGetValue(visual, out var previous))
        {
            previous.Changed -= OnRenderTransformChanged;
            _subscribedTransforms.Remove(visual);
        }

        if (visual.RenderTransform is Transform transform)
        {
            transform.Changed += OnRenderTransformChanged;
            _subscribedTransforms[visual] = transform;
        }
    }

    private void OnRenderTransformChanged(object? sender, EventArgs e)
    {
        if (_disposed)
            return;

        if (_underlayActive && SyncUnderlayLayoutImmediate())
            return;

        NotifyActivity();
        Update();
    }

    private void OnAncestorPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == Visual.EffectProperty)
        {
            if (_releasingEffects)
                return;

            if (e.OldValue is null && e.NewValue is not null && sender is Visual effectOwner)
                DeferEffectUntilSnapshot(effectOwner);

            NotifyActivity();
            if ((e.OldValue is null) != (e.NewValue is null))
                Update();
            return;
        }

        if (e.Property == Visual.IsVisibleProperty ||
            e.Property == Visual.OpacityProperty ||
            e.Property == Visual.RenderTransformProperty)
        {
            if (e.Property == Visual.RenderTransformProperty && sender is Visual visual)
            {
                UpdateTransformSubscription(visual);
                if (_underlayActive && SyncUnderlayLayoutImmediate())
                    return;
            }
            else if (_underlayActive)
            {
                if (SyncUnderlayLayoutImmediate(forceInvalidate: e.Property == Visual.OpacityProperty))
                    return;
            }

            NotifyActivity();
            Update();
        }
    }

    private void OnEffectiveViewportChanged(object? sender, EffectiveViewportChangedEventArgs e)
    {
        _effectiveViewport = e.EffectiveViewport;
        if (_underlayActive && SyncUnderlayLayoutImmediate())
            return;
        NotifyActivity();
        Update();
    }

    private void OnLayoutUpdated(object? sender, EventArgs e)
    {
        var currentSize = _owner.Bounds.Size;
        var currentOrigin = _owner.TranslatePoint(new Point(0d, 0d), _topLevel);
        var currentClientSize = _topLevel.ClientSize;
        if (currentSize == _lastLayoutBounds &&
            currentOrigin == _lastTopLevelOrigin &&
            currentClientSize == _lastClientSize &&
            (_gpuActive || _owner.RenderMode != NativeWebViewRenderMode.Composited))
        {
            return;
        }

        _owner.QueueMacOSInputRefresh();
        _lastLayoutBounds = currentSize;
        _lastTopLevelOrigin = currentOrigin;
        _lastClientSize = currentClientSize;
        if (_visual is not null)
            _visual.Size = new Vector(currentSize.Width, currentSize.Height);
        if (_underlayActive && SyncUnderlayLayoutImmediate())
            return;
        NotifyActivity();
        Update();
    }

    private void OnActivityInput(object? sender, RoutedEventArgs e) => NotifyActivity();

    private void OnActivityEvent(object? sender, EventArgs e) => NotifyActivity();

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _gpuActive = false;
        _underlayActive = false;
        ReleaseEffectHandoff();
        _lifetime.Cancel();
        CancelIdleDelay();

        var host = _owner.IsActiveInstancePresenter && _owner.MacOSHost is { IsDisposed: false } activeHost
            ? activeHost
            : null;
        _underlayHost?.Deactivate(host, showRestoredView: false);
        _underlayHost?.Dispose();
        _underlayHost = null;

        _topLevel.ScalingChanged -= OnScalingChanged;
        _topLevel.PropertyChanged -= OnTopLevelPropertyChanged;
        foreach (var transform in _subscribedTransforms.Values)
            transform.Changed -= OnRenderTransformChanged;
        _subscribedTransforms.Clear();
        for (var i = 0; i < _visibilityAncestors.Count; i++)
            _visibilityAncestors[i].PropertyChanged -= OnAncestorPropertyChanged;
        _visibilityAncestors.Clear();

        _owner.EffectiveViewportChanged -= OnEffectiveViewportChanged;
        _owner.LayoutUpdated -= OnLayoutUpdated;
        _owner.PointerPressed -= OnActivityInput;
        _owner.PointerMoved -= OnActivityInput;
        _owner.PointerWheelChanged -= OnActivityInput;
        _owner.KeyDown -= OnActivityInput;
        _owner.NavigationStarted -= OnActivityEvent;
        _owner.NavigationCompleted -= OnActivityEvent;
        _owner.ZoomFactorChanged -= OnActivityEvent;

        if (!_updateRunning)
            _ = DisposeResourcesAsync();
    }

    private async Task DisposeResourcesAsync()
    {
        if (Interlocked.Exchange(ref _resourcesDisposed, 1) != 0)
            return;

        await StopCaptureLoopAsync();
        ReleaseLastPresentedReference();

        var visual = _visual;
        var handler = _handler;
        var metalContext = _metalContext;
        var openGlContext = _openGlContext;
        _visual = null;
        _handler = null;
        _metalContext = null;
        _openGlContext = null;

        // Send ShutdownMessage BEFORE detaching visual so the compositor delivers it immediately
        // instead of waiting for the fallback timeout on an orphaned visual.
        if (visual is not null && handler is not null)
        {
            var shutdownTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            visual.SendHandlerMessage(new ShutdownMessage(shutdownTcs));
            try
            {
                await shutdownTcs.Task.WaitAsync(TimeSpan.FromMilliseconds(200));
            }
            catch
            {
            }

            if (ElementComposition.GetElementChildVisual(_owner) == visual)
                ElementComposition.SetElementChildVisual(_owner, null);

            handler.ForceCleanupAfterDetach(metalContext);
            metalContext = null;
        }
        else if (visual is not null && ElementComposition.GetElementChildVisual(_owner) == visual)
        {
            ElementComposition.SetElementChildVisual(_owner, null);
        }

        metalContext?.Dispose();
        openGlContext?.Dispose();
        _lifetime.Dispose();
    }

    private sealed class EffectHandoff
    {
        private int _snapshotDrawn;
        public Dictionary<Visual, IDisposable?> HeldEffects { get; } = [];
        public IDisposable? Timeout { get; set; }
        public bool TryMarkSnapshotDrawn() => Interlocked.Exchange(ref _snapshotDrawn, 1) == 0;
    }

    private readonly struct ProbeResult(
        MacOSSkiaBackend backend,
        MacOSMetalGpuContext? metalContext,
        MacOSOpenGlGpuContext? openGlContext) : IDisposable
    {
        public MacOSSkiaBackend Backend { get; } = backend;
        public MacOSMetalGpuContext? MetalContext { get; } = metalContext;
        public MacOSOpenGlGpuContext? OpenGlContext { get; } = openGlContext;

        public void Dispose()
        {
            MetalContext?.Dispose();
            OpenGlContext?.Dispose();
        }
    }

    private sealed class ShutdownMessage(TaskCompletionSource completion)
    {
        public TaskCompletionSource Completion { get; } = completion;
    }

    private sealed class MacOSVisualHandler(
        MacOSSkiaBridge bridge,
        byte[]? preferredDeviceLuid,
        TaskCompletionSource<ProbeResult> probeTcs)
        : CompositionCustomVisualHandler
    {
        private readonly object _handlerLock = new();
        private MacOSCompositedPresenter? _owner;
        private MacOSMetalGpuContext? _metalContext;
        private MacOSOpenGlGpuContext? _openGlContext;

        private MacOSRawSnapshot? _pendingSnapshot;
        private MacOSMetalGpuContext.MetalPresentedFrame? _currentMetalFrame;
        private MacOSMetalGpuContext.MetalPresentedFrame? _retiringMetalFrame1;
        private MacOSMetalGpuContext.MetalPresentedFrame? _retiringMetalFrame2;
        private int _currentWidth;
        private int _currentHeight;
        private IDisposable? _currentImage;
        private IDisposable? _opacityPaint;
        private IDisposable? _clearPaint;
        private IDisposable? _dstOutPaint;
        private byte _opacityPaintAlpha;
        private byte _dstOutPaintAlpha;
        private int _retirementDrainTicks;
        private TaskCompletionSource? _pendingVsyncTcs;
        private bool _underlayHoleActive;
        private bool _underlayHoleUntilSnapshot;
        private bool _probed;
        private bool _shutDown;

        public bool SetUnderlayHoleActive(bool active, bool untilSnapshot = false)
        {
            lock (_handlerLock)
            {
                if (_underlayHoleActive == active && _underlayHoleUntilSnapshot == untilSnapshot)
                    return false;
                _underlayHoleActive = active;
                _underlayHoleUntilSnapshot = untilSnapshot;
                return true;
            }
        }

        public Task ArmNextVsync()
        {
            lock (_handlerLock)
            {
                if (_shutDown)
                    return Task.CompletedTask;

                _pendingVsyncTcs?.TrySetResult();
                _pendingVsyncTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                return _pendingVsyncTcs.Task;
            }
        }

        public void Attach(
            MacOSCompositedPresenter owner,
            MacOSMetalGpuContext? metalContext,
            MacOSOpenGlGpuContext? openGlContext)
        {
            lock (_handlerLock)
            {
                _owner = owner;
                _metalContext = metalContext;
                _openGlContext = openGlContext;
            }
        }

        public bool SubmitSnapshot(MacOSRawSnapshot snapshot, out bool droppedPrevious)
        {
            droppedPrevious = false;
            lock (_handlerLock)
            {
                if (_shutDown)
                    return false;

                if (_pendingSnapshot is not null)
                {
                    _pendingSnapshot.Dispose();
                    droppedPrevious = true;
                }

                _pendingSnapshot = snapshot;
                return true;
            }
        }

        public void DiscardPendingSnapshot()
        {
            lock (_handlerLock)
            {
                _pendingSnapshot?.Dispose();
                _pendingSnapshot = null;
            }
        }

        private void ClearFramesOnRenderThread(MacOSMetalGpuContext? metalContextToDispose = null)
        {
            MacOSMetalGpuContext.MetalPresentedFrame? f0;
            MacOSMetalGpuContext.MetalPresentedFrame? f1;
            MacOSMetalGpuContext.MetalPresentedFrame? f2;
            lock (_handlerLock)
            {
                _pendingSnapshot?.Dispose();
                _pendingSnapshot = null;
                _currentImage?.Dispose();
                _currentImage = null;
                f0 = _currentMetalFrame;
                f1 = _retiringMetalFrame1;
                f2 = _retiringMetalFrame2;
                _currentMetalFrame = null;
                _retiringMetalFrame1 = null;
                _retiringMetalFrame2 = null;
                _currentWidth = 0;
                _currentHeight = 0;
            }

            if (f0 is null && f1 is null && f2 is null && metalContextToDispose is null)
                return;

            // Allow any in-flight Metal command buffer from the previous draw pass to complete
            // before releasing zero-copy MTLBuffers or reusable MTLTextures.
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(60).ConfigureAwait(false);
                    var pool = MacOSGpuNative.objc_autoreleasePoolPush();
                    try
                    {
                        f2?.Dispose();
                        f1?.Dispose();
                        f0?.Dispose();
                        metalContextToDispose?.Dispose();
                    }
                    finally
                    {
                        MacOSGpuNative.objc_autoreleasePoolPop(pool);
                    }
                }
                catch
                {
                    // Best-effort deferred native cleanup must never surface unobserved task exceptions.
                }
            });
        }

        public void ForceCleanupAfterDetach(MacOSMetalGpuContext? metalContextToDispose = null)
        {
            TaskCompletionSource? vsyncTcs;
            lock (_handlerLock)
            {
                _shutDown = true;
                vsyncTcs = _pendingVsyncTcs;
                _pendingVsyncTcs = null;
                _opacityPaint?.Dispose();
                _opacityPaint = null;
                _clearPaint?.Dispose();
                _clearPaint = null;
                _dstOutPaint?.Dispose();
                _dstOutPaint = null;
                _openGlContext?.DestroyResources(contextIsCurrent: false);
            }

            ClearFramesOnRenderThread(metalContextToDispose);
            vsyncTcs?.TrySetResult();
        }

        public override void OnMessage(object message)
        {
            if (message is ShutdownMessage shutdown)
            {
                TaskCompletionSource? vsyncTcs;
                lock (_handlerLock)
                {
                    _shutDown = true;
                    vsyncTcs = _pendingVsyncTcs;
                    _pendingVsyncTcs = null;
                    _opacityPaint?.Dispose();
                    _opacityPaint = null;
                    _clearPaint?.Dispose();
                    _clearPaint = null;
                    _dstOutPaint?.Dispose();
                    _dstOutPaint = null;
                    _openGlContext?.DestroyResources(contextIsCurrent: _openGlContext.IsCurrentContext());
                }

                ClearFramesOnRenderThread();
                vsyncTcs?.TrySetResult();
                shutdown.Completion.TrySetResult();
                return;
            }

            if (ReferenceEquals(message, ClearFramesMessage))
            {
                ClearFramesOnRenderThread();
                if (!_shutDown)
                    Invalidate();
                return;
            }

            if (ReferenceEquals(message, WakeMessage))
            {
                if (!_probed)
                    Invalidate();
                return;
            }

            if (ReferenceEquals(message, RequestVsyncMessage))
            {
                if (!_shutDown)
                    RegisterForNextAnimationFrameUpdate();
                return;
            }

            if (ReferenceEquals(message, FrameReadyMessage))
            {
                if (!_shutDown)
                {
                    Invalidate();
                    RegisterForNextAnimationFrameUpdate();
                }
            }
        }

        public override void OnAnimationFrameUpdate()
        {
            var shouldKeepDraining = false;
            var hasPendingSnapshot = false;
            TaskCompletionSource? vsyncTcs;
            lock (_handlerLock)
            {
                vsyncTcs = _pendingVsyncTcs;
                _pendingVsyncTcs = null;

                if (_shutDown)
                {
                    // Complete any waiting capture outside the lock below.
                }
                else if (_pendingSnapshot is not null)
                {
                    hasPendingSnapshot = true;
                }
                else if (_retiringMetalFrame1 is not null || _retiringMetalFrame2 is not null)
                {
                    // Drain retired zero-copy Metal frames 2 render ticks after going idle so
                    // idle memory drops back to only the single active displayed frame.
                    _retirementDrainTicks++;
                    if (_retirementDrainTicks >= 2)
                    {
                        _retiringMetalFrame2?.Dispose();
                        _retiringMetalFrame2 = _retiringMetalFrame1;
                        _retiringMetalFrame1 = null;
                        _retirementDrainTicks = 0;
                    }

                    shouldKeepDraining = _retiringMetalFrame1 is not null || _retiringMetalFrame2 is not null;
                }
            }

            vsyncTcs?.TrySetResult();

            if (hasPendingSnapshot)
            {
                Invalidate();
                RegisterForNextAnimationFrameUpdate();
            }
            else if (shouldKeepDraining)
            {
                RegisterForNextAnimationFrameUpdate();
            }
        }

        public override void OnRender(ImmediateDrawingContext drawingContext)
        {
            var pool = MacOSGpuNative.objc_autoreleasePoolPush();
            try
            {
                OnRenderCore(drawingContext);
            }
            finally
            {
                MacOSGpuNative.objc_autoreleasePoolPop(pool);
            }
        }

        private void OnRenderCore(ImmediateDrawingContext drawingContext)
        {
            if (!_probed)
            {
                _probed = true;
                ProbeResult probed = default;
                try
                {
                    if (bridge.TryLease(drawingContext, out var probeLease))
                    {
                        using (probeLease)
                        {
                            if (probeLease.Backend == MacOSSkiaBackend.Metal)
                            {
                                var metalCtx = MacOSMetalGpuContext.TryCreate(preferredDeviceLuid);
                                if (metalCtx is not null)
                                    probed = new ProbeResult(MacOSSkiaBackend.Metal, metalCtx, null);
                            }
                            else if (probeLease.Backend == MacOSSkiaBackend.OpenGL)
                            {
                                var glCtx = MacOSOpenGlGpuContext.TryCreateFromCurrentContext();
                                if (glCtx is not null)
                                    probed = new ProbeResult(MacOSSkiaBackend.OpenGL, null, glCtx);
                            }
                        }
                    }
                }
                catch
                {
                    probed.Dispose();
                    probed = default;
                }

                if (!probeTcs.TrySetResult(probed))
                    probed.Dispose();
                return;
            }

            string? failureMessage = null;
            var presentedNewFrame = false;
            MacOSCompositedPresenter? owner;

            lock (_handlerLock)
            {
                if (_shutDown)
                    return;

                owner = _owner;
                if (owner is null || owner._disposed)
                    return;

                var pending = _pendingSnapshot;
                _pendingSnapshot = null;

                if (_underlayHoleActive || (_underlayHoleUntilSnapshot && pending is null && _currentImage is null))
                {
                    pending?.Dispose();
                    if ((float)EffectiveSize.X <= 0f || (float)EffectiveSize.Y <= 0f)
                        return;

                    if (!bridge.TryLease(drawingContext, out var underlayLease))
                    {
                        failureMessage = "macOS Skia GPU lease is unavailable.";
                    }
                    else
                    {
                        try
                        {
                            using (underlayLease)
                                DrawUnderlayHole(underlayLease);
                        }
                        catch (Exception ex)
                        {
                            failureMessage = $"macOS hardware underlay render failed: {ex.Message}";
                        }
                    }

                    // Underlay presentation does not emit per-frame snapshot uploads; stop here.
                    goto RenderComplete;
                }

                if (pending is null && _currentImage is null)
                    return;

                if (!bridge.TryLease(drawingContext, out var lease))
                {
                    pending?.Dispose();
                    failureMessage = "macOS Skia GPU lease is unavailable.";
                }
                else
                {
                    try
                    {
                        using (lease)
                        {
                            if (pending is not null)
                            {
                                if (lease.Backend == MacOSSkiaBackend.Metal && _metalContext is { } metalCtx)
                                {
                                    var frame = metalCtx.AcquireFrame(pending, bridge);
                                    if (frame is not null)
                                    {
                                        var image = bridge.CreateBorrowedImage(
                                            lease.GrContext,
                                            frame.BackendTexture,
                                            frame.IsBgra,
                                            frame.IsOpaque);
                                        if (image is not null)
                                        {
                                            // Keep 2 retired frames alive across Metal command buffer execution
                                            // so the GPU finishes sampling before releasing textures/buffers.
                                            _retiringMetalFrame2?.Dispose();
                                            _retiringMetalFrame2 = _retiringMetalFrame1;
                                            _retiringMetalFrame1 = _currentMetalFrame;
                                            _retirementDrainTicks = 0;

                                            _currentImage?.Dispose();
                                            _currentImage = image;
                                            _currentMetalFrame = frame;
                                            _currentWidth = frame.Width;
                                            _currentHeight = frame.Height;
                                            presentedNewFrame = true;
                                        }
                                        else
                                        {
                                            frame.Dispose();
                                        }
                                    }
                                }
                                else if (lease.Backend == MacOSSkiaBackend.OpenGL && _openGlContext is { } glCtx)
                                {
                                    var width = pending.PixelWidth;
                                    var height = pending.PixelHeight;
                                    var isOpaque = pending.IsOpaque;
                                    var backendTexture = glCtx.UploadFrame(pending, bridge, lease.GrContext, out var reallocated);
                                    if (reallocated)
                                    {
                                        _currentImage?.Dispose();
                                        _currentImage = null;
                                        _currentWidth = 0;
                                        _currentHeight = 0;
                                    }

                                    if (backendTexture is not null)
                                    {
                                        // glTexImage2D with GL_RGBA8 internal format swizzles GL_BGRA uploads to RGBA8.
                                        var image = bridge.CreateBorrowedImage(
                                            lease.GrContext,
                                            backendTexture,
                                            isBgra: false,
                                            isOpaque: isOpaque);
                                        if (image is not null)
                                        {
                                            _currentImage?.Dispose();
                                            _currentImage = image;
                                            _currentWidth = width;
                                            _currentHeight = height;
                                            presentedNewFrame = true;
                                        }
                                    }
                                }
                                else
                                {
                                    pending.Dispose();
                                }
                            }

                            if (_currentImage is not null && _currentWidth > 0 && _currentHeight > 0)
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
                                        _currentWidth,
                                        _currentHeight,
                                        dstWidth,
                                        dstHeight,
                                        paint);
                                }
                            }
                            else if (_underlayHoleUntilSnapshot)
                            {
                                DrawUnderlayHole(lease);
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        failureMessage = $"macOS GPU composition render failed: {ex.Message}";
                    }
                }

            RenderComplete:;
            }

            if (failureMessage is not null)
                owner.NotifyRenderFailure(failureMessage);
            else if (presentedNewFrame)
                owner.NotifyFramePresented();
        }

        private void DrawUnderlayHole(MacOSSkiaBridge.SkiaLease lease)
        {
            var dstWidth = (float)EffectiveSize.X;
            var dstHeight = (float)EffectiveSize.Y;
            var opacity = lease.CurrentOpacity;
            if (dstWidth <= 0f || dstHeight <= 0f || opacity <= 0d)
                return;

            if (opacity >= 0.999)
            {
                _clearPaint ??= bridge.CreateClearPaint();
                bridge.DrawRect(lease.SkCanvas, dstWidth, dstHeight, _clearPaint);
                return;
            }

            var alpha = (byte)Math.Clamp((int)Math.Round(opacity * 255.0), 1, 255);
            if (_dstOutPaint is null)
            {
                _dstOutPaint = bridge.CreateDstOutPaint(alpha);
                _dstOutPaintAlpha = alpha;
            }
            else if (_dstOutPaintAlpha != alpha)
            {
                bridge.SetPaintAlpha(_dstOutPaint, alpha);
                _dstOutPaintAlpha = alpha;
            }

            bridge.DrawRect(lease.SkCanvas, dstWidth, dstHeight, _dstOutPaint);
        }
    }
}
