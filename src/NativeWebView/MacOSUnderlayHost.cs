using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Avalonia;
using NativeWebView.Interop;

namespace NativeWebView.Controls;

/// <summary>
/// Manages the native AppKit underlay container positioned <c>NSWindowBelow</c> Avalonia's
/// <c>AvnView</c> (<c>CAMetalLayer</c>/<c>CAOpenGLLayer</c>) and routes AppKit mouse, wheel,
/// gesture, and focus events through a shared per-window public <c>NSEvent</c> local monitor
/// whenever Avalonia's visual hit-test resolves to the <see cref="NativeWebView"/> rather than
/// an Avalonia overlay control layered above it.
/// </summary>
internal sealed class MacOSUnderlayHost : IDisposable
{
    private const nint NSWindowBelow = -1;
    private const nuint NSWindowOcclusionStateVisible = 1u << 1;

    private const ulong EventTypeLeftMouseDown = 1;
    private const ulong EventTypeLeftMouseUp = 2;
    private const ulong EventTypeRightMouseDown = 3;
    private const ulong EventTypeRightMouseUp = 4;
    private const ulong EventTypeMouseMoved = 5;
    private const ulong EventTypeLeftMouseDragged = 6;
    private const ulong EventTypeRightMouseDragged = 7;
    private const ulong EventTypeMouseEntered = 8;
    private const ulong EventTypeMouseExited = 9;
    private const ulong EventTypeBeginGesture = 19;
    private const ulong EventTypeEndGesture = 20;
    private const ulong EventTypeScrollWheel = 22;
    private const ulong EventTypeOtherMouseDown = 25;
    private const ulong EventTypeOtherMouseUp = 26;
    private const ulong EventTypeOtherMouseDragged = 27;
    private const ulong EventTypeMagnify = 30;
    private const ulong EventTypeSmartMagnify = 32;
    private const ulong TrackingMouseEnteredAndExited = 1UL << 0;
    private const ulong TrackingMouseMoved = 1UL << 1;
    private const nuint ScrollPhaseBegan = 1u << 0;
    private const nuint ScrollPhaseEnded = 1u << 3;
    private const nuint ScrollPhaseCancelled = 1u << 4;
    private const nuint ScrollPhaseMayBegin = 1u << 5;

    private const ulong MonitoredEventMask =
        (1UL << (int)EventTypeLeftMouseDown) |
        (1UL << (int)EventTypeLeftMouseUp) |
        (1UL << (int)EventTypeRightMouseDown) |
        (1UL << (int)EventTypeRightMouseUp) |
        (1UL << (int)EventTypeMouseMoved) |
        (1UL << (int)EventTypeLeftMouseDragged) |
        (1UL << (int)EventTypeRightMouseDragged) |
        (1UL << (int)EventTypeMouseExited) |
        (1UL << (int)EventTypeBeginGesture) |
        (1UL << (int)EventTypeEndGesture) |
        (1UL << (int)EventTypeScrollWheel) |
        (1UL << (int)EventTypeOtherMouseDown) |
        (1UL << (int)EventTypeOtherMouseUp) |
        (1UL << (int)EventTypeOtherMouseDragged) |
        (1UL << (int)EventTypeMagnify) |
        (1UL << (int)EventTypeSmartMagnify);

    private readonly IntPtr _windowHandle;
    private readonly IntPtr _contentViewHandle;
    private readonly IntPtr _avnViewHandle;
    private readonly bool _avnViewIsFlipped;
    private readonly Func<Point, bool> _isPointTargetingWebView;
    private readonly Func<IntPtr> _getWebViewHandle;
    private readonly Func<double> _getClientHeight;
    private readonly Action? _onNativeActivity;

    private IntPtr _containerViewHandle;
    private IntPtr _activeMouseTarget;
    private ulong _activeMouseButton;
    private Rect _lastContainerBoundsInTopLevel;
    private CGRect _lastAppliedContainerRect;
    private CGRect _lastAppliedChildRect;
    private IntPtr _lastAppliedWebViewHandle;
    private bool _hasAppliedLayout;
    private bool _lastAppliedHidden = true;
    private bool _layerMasksApplied;
    private bool _pointerOverWebView;
    private bool _registeredInMonitor;
    private bool _inputEnabled = true;
    private bool _isActive;
    private int _disposeState;

    private MacOSUnderlayHost(
        IntPtr windowHandle,
        IntPtr contentViewHandle,
        IntPtr avnViewHandle,
        bool avnViewIsFlipped,
        IntPtr containerViewHandle,
        bool layerMasksApplied,
        Func<Point, bool> isPointTargetingWebView,
        Func<IntPtr> getWebViewHandle,
        Func<double> getClientHeight,
        Action? onNativeActivity)
    {
        _windowHandle = windowHandle;
        _contentViewHandle = contentViewHandle;
        _avnViewHandle = avnViewHandle;
        _avnViewIsFlipped = avnViewIsFlipped;
        _containerViewHandle = containerViewHandle;
        _layerMasksApplied = layerMasksApplied;
        _isPointTargetingWebView = isPointTargetingWebView;
        _getWebViewHandle = getWebViewHandle;
        _getClientHeight = getClientHeight;
        _onNativeActivity = onNativeActivity;
    }

    public IntPtr ContainerViewHandle => _containerViewHandle;

    public bool IsActive => _isActive && Volatile.Read(ref _disposeState) == 0;

    public bool IsWindowOccluded =>
        Volatile.Read(ref _disposeState) != 0 ||
        _windowHandle == IntPtr.Zero ||
        !Native.IsMainThread() ||
        (Native.SendNUInt(_windowHandle, Native.SelOcclusionState) & NSWindowOcclusionStateVisible) == 0;

    public bool WouldOverlapActiveSibling(Point originInTopLevel, Size controlSize, Rect? effectiveViewport)
    {
        if (Volatile.Read(ref _disposeState) != 0 || _windowHandle == IntPtr.Zero)
            return false;

        if (!TryComputeUnderlayGeometry(
                originInTopLevel.X,
                originInTopLevel.Y,
                controlSize.Width,
                controlSize.Height,
                effectiveViewport,
                out var geom))
        {
            return false;
        }

        var nextBoundsInTopLevel = new Rect(
            geom.ContainerTopLevelX,
            geom.ContainerTopLevelY,
            geom.ContainerWidth,
            geom.ContainerHeight);
        return WindowEventRouter.HasOverlappingActiveSibling(_windowHandle, this, nextBoundsInTopLevel);
    }

    internal static bool IsScrollGestureStart(nuint phase, nuint momentum) =>
        momentum == 0 && (phase == 0 || (phase & (ScrollPhaseBegan | ScrollPhaseMayBegin)) != 0);

    internal static bool IsScrollGestureTerminal(nuint phase, nuint momentum) =>
        (momentum & (ScrollPhaseEnded | ScrollPhaseCancelled)) != 0 ||
        (momentum == 0 && (phase & ScrollPhaseCancelled) != 0);

    /// <summary>
    /// Computes clipped underlay container bounds (in Avalonia TopLevel DIP coordinates) and
    /// child <c>WKWebView</c> frame offset inside the non-flipped AppKit clipping container.
    /// </summary>
    internal static bool TryComputeUnderlayGeometry(
        double originInTopLevelX,
        double originInTopLevelY,
        double fullWidth,
        double fullHeight,
        Rect? effectiveViewport,
        out UnderlayGeometry geometry)
    {
        geometry = default;
        if (!double.IsFinite(originInTopLevelX) || !double.IsFinite(originInTopLevelY) ||
            !double.IsFinite(fullWidth) || !double.IsFinite(fullHeight) ||
            fullWidth <= 0d || fullHeight <= 0d)
        {
            return false;
        }

        var localBounds = new Rect(0d, 0d, fullWidth, fullHeight);
        var visibleLocal = effectiveViewport is { } viewport
            ? localBounds.Intersect(viewport)
            : localBounds;

        if (visibleLocal.Width <= 0d || visibleLocal.Height <= 0d)
            return false;

        // Inside a non-flipped NSView container (origin at bottom-left), a child extending below
        // the bottom edge starts at negative Y equal to -(fullHeight - visibleLocal.Bottom).
        var childX = -visibleLocal.X;
        var childY = visibleLocal.Bottom - fullHeight;

        geometry = new UnderlayGeometry(
            ContainerTopLevelX: originInTopLevelX + visibleLocal.X,
            ContainerTopLevelY: originInTopLevelY + visibleLocal.Y,
            ContainerWidth: visibleLocal.Width,
            ContainerHeight: visibleLocal.Height,
            ChildOffsetX: childX,
            ChildOffsetY: childY,
            ChildWidth: fullWidth,
            ChildHeight: fullHeight);
        return true;
    }

    public static MacOSUnderlayHost? TryCreate(
        IntPtr windowHandle,
        Func<Point, bool> isPointTargetingWebView,
        Func<IntPtr> getWebViewHandle,
        Func<double> getClientHeight,
        Action? onNativeActivity = null)
    {
        if (!OperatingSystem.IsMacOS() || windowHandle == IntPtr.Zero || !Native.IsMainThread())
            return null;

        if (!Native.SendBoolIntPtr(windowHandle, Native.SelRespondsToSelector, Native.SelContentView))
            return null;

        var contentView = Native.SendIntPtr(windowHandle, Native.SelContentView);
        if (contentView == IntPtr.Zero)
            return null;

        var avnView = FindAvnView(contentView);
        if (avnView == IntPtr.Zero)
            return null;

        var container = Native.SendIntPtrCGRect(
            Native.SendIntPtr(Native.NSViewClass, Native.SelAlloc),
            Native.SelInitWithFrame,
            new CGRect(new CGPoint(0d, 0d), new CGSize(1d, 1d)));
        if (container == IntPtr.Zero)
            return null;

        Native.SendVoidByte(container, Native.SelSetWantsLayer, 1);
        // On macOS 14+ (Sonoma/Sequoia), NSView.clipsToBounds defaults to NO.
        if (Native.SendBoolIntPtr(container, Native.SelRespondsToSelector, Native.SelSetClipsToBounds))
            Native.SendVoidByte(container, Native.SelSetClipsToBounds, 1);
        Native.SendVoidByte(container, Native.SelSetHidden, 1);

        Native.SendVoidIntPtrNIntIntPtr(
            contentView,
            Native.SelAddSubviewPositionedRelativeTo,
            container,
            NSWindowBelow,
            avnView);

        // Backing CALayer may be created lazily upon window attachment; apply masksToBounds after addSubview.
        var layer = Native.SendIntPtr(container, Native.SelLayer);
        var layerMasksApplied = false;
        if (layer != IntPtr.Zero)
        {
            Native.SendVoidByte(layer, Native.SelSetMasksToBounds, 1);
            layerMasksApplied = true;
        }

        var avnViewIsFlipped = Native.SendBool(avnView, Native.SelIsFlipped);

        return new MacOSUnderlayHost(
            windowHandle,
            contentView,
            avnView,
            avnViewIsFlipped,
            container,
            layerMasksApplied,
            isPointTargetingWebView,
            getWebViewHandle,
            getClientHeight,
            onNativeActivity);
    }

    public bool UpdateLayout(
        MacOSNativeWebViewHost host,
        Point originInTopLevel,
        Size controlSize,
        double clientHeight,
        Rect? effectiveViewport,
        bool isVisible,
        out bool visualStateChanged)
    {
        visualStateChanged = false;
        if (Volatile.Read(ref _disposeState) != 0 || _containerViewHandle == IntPtr.Zero || !Native.IsMainThread())
            return false;

        if (!_layerMasksApplied)
        {
            var layer = Native.SendIntPtr(_containerViewHandle, Native.SelLayer);
            if (layer != IntPtr.Zero)
            {
                Native.SendVoidByte(layer, Native.SelSetMasksToBounds, 1);
                _layerMasksApplied = true;
            }
        }

        if (!isVisible || !TryComputeUnderlayGeometry(
                originInTopLevel.X,
                originInTopLevel.Y,
                controlSize.Width,
                controlSize.Height,
                effectiveViewport,
                out var geom))
        {
            visualStateChanged = !_hasAppliedLayout || !_lastAppliedHidden || _isActive;
            _isActive = false;
            _lastContainerBoundsInTopLevel = default;
            _hasAppliedLayout = true;
            _lastAppliedHidden = true;
            _lastAppliedWebViewHandle = host.ViewHandle;
            ClearActiveMouseTarget();
            _pointerOverWebView = false;
            Native.SendVoidByte(_containerViewHandle, Native.SelSetHidden, 1);
            host.AttachToUnderlayContainer(
                _containerViewHandle,
                _avnViewHandle,
                _contentViewHandle,
                0d,
                0d,
                Math.Max(1d, controlSize.Width),
                Math.Max(1d, controlSize.Height),
                hidden: true);
            return true;
        }

        var nextBoundsInTopLevel = new Rect(
            geom.ContainerTopLevelX,
            geom.ContainerTopLevelY,
            geom.ContainerWidth,
            geom.ContainerHeight);

        // If another active underlay in the same window overlaps this rectangle, fall back to GPU snapshots
        // for this control so Avalonia visual Z-order is preserved cleanly.
        if (WindowEventRouter.HasOverlappingActiveSibling(_windowHandle, this, nextBoundsInTopLevel))
            return false;

        // Convert Avalonia TopLevel DIP rect into AvnView coordinates, then into contentView coordinates
        // using CGPoint conversions (ABI-safe on both ARM64 and x86_64 without objc_msgSend_stret).
        var avnTop = _avnViewIsFlipped ? geom.ContainerTopLevelY : clientHeight - geom.ContainerTopLevelY - geom.ContainerHeight;
        var p0 = Native.SendCGPointCGPointIntPtr(
            _contentViewHandle,
            Native.SelConvertPointFromView,
            new CGPoint(geom.ContainerTopLevelX, avnTop),
            _avnViewHandle);
        var p1 = Native.SendCGPointCGPointIntPtr(
            _contentViewHandle,
            Native.SelConvertPointFromView,
            new CGPoint(geom.ContainerTopLevelX + geom.ContainerWidth, avnTop + geom.ContainerHeight),
            _avnViewHandle);

        var rectInContent = new CGRect(
            new CGPoint(Math.Min(p0.X, p1.X), Math.Min(p0.Y, p1.Y)),
            new CGSize(Math.Max(1d, Math.Abs(p1.X - p0.X)), Math.Max(1d, Math.Abs(p1.Y - p0.Y))));
        var childRect = new CGRect(
            new CGPoint(geom.ChildOffsetX, geom.ChildOffsetY),
            new CGSize(Math.Max(1d, geom.ChildWidth), Math.Max(1d, geom.ChildHeight)));

        _lastContainerBoundsInTopLevel = nextBoundsInTopLevel;

        var geometryChanged = !_hasAppliedLayout ||
            _lastAppliedHidden ||
            _lastAppliedWebViewHandle != host.ViewHandle ||
            !AreClose(_lastAppliedContainerRect, rectInContent) ||
            !AreClose(_lastAppliedChildRect, childRect);

        if (geometryChanged)
        {
            Native.SendVoidCGRect(_containerViewHandle, Native.SelSetFrame, rectInContent);
            Native.SendVoidByte(_containerViewHandle, Native.SelSetHidden, 0);
        }

        // Register the AvnView hitTest: passthrough hook and mark active BEFORE reparenting WKWebView
        // into the underlay container so AppKit's tracking-area manager evaluates WKMouseTrackingObserver
        // through AvnView immediately when switching Embedded -> Composited with the cursor already inside.
        var wasActive = _isActive;
        var wasRegistered = _registeredInMonitor;
        EnsureRegisteredInMonitor();
        _isActive = true;

        if (!host.AttachToUnderlayContainer(
                _containerViewHandle,
                _avnViewHandle,
                _contentViewHandle,
                geom.ChildOffsetX,
                geom.ChildOffsetY,
                geom.ChildWidth,
                geom.ChildHeight,
                hidden: false))
        {
            _isActive = wasActive;
            if (!wasRegistered)
                UnregisterFromMonitor();
            return false;
        }

        _hasAppliedLayout = true;
        _lastAppliedHidden = false;
        _lastAppliedContainerRect = rectInContent;
        _lastAppliedChildRect = childRect;
        _lastAppliedWebViewHandle = host.ViewHandle;
        visualStateChanged = geometryChanged || !wasActive;
        return true;
    }

    public void Deactivate(MacOSNativeWebViewHost? host, bool showRestoredView = true)
    {
        _isActive = false;
        _hasAppliedLayout = false;
        _lastAppliedHidden = true;
        _lastContainerBoundsInTopLevel = default;
        _pointerOverWebView = false;

        if (!Native.IsMainThread())
        {
            var container = _containerViewHandle;
            var activeTarget = Interlocked.Exchange(ref _activeMouseTarget, IntPtr.Zero);
            _activeMouseButton = 0;
            MacOSMainThreadDispatch.Post(() =>
            {
                UnregisterFromMonitor();
                if (activeTarget != IntPtr.Zero)
                    Native.SendVoid(activeTarget, Native.SelRelease);
                if (container != IntPtr.Zero)
                    Native.SendVoidByte(container, Native.SelSetHidden, 1);
                host?.DetachFromUnderlayContainer(showRestoredView);
            });
            return;
        }

        ClearActiveMouseTarget();
        UnregisterFromMonitor();

        if (_containerViewHandle != IntPtr.Zero)
            Native.SendVoidByte(_containerViewHandle, Native.SelSetHidden, 1);

        host?.DetachFromUnderlayContainer(showRestoredView);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposeState, 1) != 0)
            return;

        _isActive = false;
        _hasAppliedLayout = false;
        _lastAppliedHidden = true;
        _lastContainerBoundsInTopLevel = default;
        _pointerOverWebView = false;

        var container = Interlocked.Exchange(ref _containerViewHandle, IntPtr.Zero);
        var activeTarget = Interlocked.Exchange(ref _activeMouseTarget, IntPtr.Zero);
        _activeMouseButton = 0;

        if (Native.IsMainThread())
        {
            CleanupNativeOnMainThread(container, activeTarget);
        }
        else
        {
            MacOSMainThreadDispatch.Post(() => CleanupNativeOnMainThread(container, activeTarget));
        }
    }

    private void CleanupNativeOnMainThread(IntPtr container, IntPtr activeTarget)
    {
        UnregisterFromMonitor();
        if (activeTarget != IntPtr.Zero)
            Native.SendVoid(activeTarget, Native.SelRelease);
        if (container != IntPtr.Zero)
        {
            Native.SendVoid(container, Native.SelRemoveFromSuperview);
            Native.SendVoid(container, Native.SelRelease);
        }
    }

    private void EnsureRegisteredInMonitor()
    {
        if (_registeredInMonitor || Volatile.Read(ref _disposeState) != 0 || !Native.IsMainThread())
            return;

        WindowEventRouter.Register(_windowHandle, this);
        _registeredInMonitor = true;
    }

    private void UnregisterFromMonitor()
    {
        if (!_registeredInMonitor)
            return;

        _registeredInMonitor = false;
        WindowEventRouter.Unregister(_windowHandle, this);
    }

    private void SetActiveMouseTarget(IntPtr target, ulong buttonEventType)
    {
        if (_activeMouseTarget == target)
        {
            _activeMouseButton = buttonEventType;
            return;
        }

        var previous = _activeMouseTarget;
        _activeMouseTarget = target != IntPtr.Zero ? Native.SendIntPtr(target, Native.SelRetain) : IntPtr.Zero;
        _activeMouseButton = _activeMouseTarget != IntPtr.Zero ? buttonEventType : 0;
        if (previous != IntPtr.Zero)
            Native.SendVoid(previous, Native.SelRelease);
    }

    private void ClearActiveMouseTarget()
    {
        var target = Interlocked.Exchange(ref _activeMouseTarget, IntPtr.Zero);
        _activeMouseButton = 0;
        if (target != IntPtr.Zero && Native.IsMainThread())
            Native.SendVoid(target, Native.SelRelease);
    }

    private void ResetHoverAndCapture()
    {
        if (_pointerOverWebView)
            DispatchTrackingMouseExited(default, IntPtr.Zero);
        ClearActiveMouseTarget();
    }

    internal void SetInputEnabled(bool enabled)
    {
        if (_inputEnabled == enabled)
            return;

        _inputEnabled = enabled;
        if (!enabled)
        {
            ResetHoverAndCapture();
            if (_windowHandle != IntPtr.Zero && _avnViewHandle != IntPtr.Zero && Native.IsMainThread())
                Native.SendVoidIntPtr(_windowHandle, Native.SelInvalidateCursorRectsForView, _avnViewHandle);
        }
    }

    internal bool ShouldPassThroughHitTest(Point avaloniaPoint)
    {
        if (!_inputEnabled || Volatile.Read(ref _disposeState) != 0 || !_isActive || _containerViewHandle == IntPtr.Zero)
            return false;

        if (!ContainsTopLevelPoint(avaloniaPoint) || !_isPointTargetingWebView(avaloniaPoint))
            return false;

        var webView = _getWebViewHandle();
        return webView != IntPtr.Zero && Native.SendIntPtr(webView, Native.SelSuperview) == _containerViewHandle;
    }

    internal void NotifyNativeActivity() => _onNativeActivity?.Invoke();

    private bool HasActiveCapture => _inputEnabled && _activeMouseButton != 0 && _activeMouseTarget != IntPtr.Zero;

    private bool ContainsTopLevelPoint(Point avaloniaPoint) =>
        _isActive && Volatile.Read(ref _disposeState) == 0 && _lastContainerBoundsInTopLevel.Contains(avaloniaPoint);

    private Point ConvertWindowPointToAvalonia(CGPoint locInWindow)
    {
        var ptInAvn = Native.SendCGPointCGPointIntPtr(_avnViewHandle, Native.SelConvertPointFromView, locInWindow, IntPtr.Zero);
        var avaloniaY = _avnViewIsFlipped
            ? ptInAvn.Y
            : _getClientHeight() - ptInAvn.Y;
        return new Point(ptInAvn.X, avaloniaY);
    }

    private bool TryHandleCapturedEvent(ulong eventType, IntPtr nsEvent)
    {
        if (_activeMouseButton == 0 || _activeMouseTarget == IntPtr.Zero)
            return false;

        if (eventType == EventTypeLeftMouseDragged && _activeMouseButton == EventTypeLeftMouseDown)
        {
            DispatchRetainedEvent(_activeMouseTarget, Native.SelMouseDragged, nsEvent);
            return true;
        }
        if (eventType == EventTypeLeftMouseUp && _activeMouseButton == EventTypeLeftMouseDown)
        {
            var target = Interlocked.Exchange(ref _activeMouseTarget, IntPtr.Zero);
            _activeMouseButton = 0;
            try
            {
                if (target != IntPtr.Zero)
                    Native.SendVoidIntPtr(target, Native.SelMouseUp, nsEvent);
            }
            finally
            {
                if (target != IntPtr.Zero)
                    Native.SendVoid(target, Native.SelRelease);
            }
            return true;
        }
        if (eventType == EventTypeRightMouseDragged && _activeMouseButton == EventTypeRightMouseDown)
        {
            DispatchRetainedEvent(_activeMouseTarget, Native.SelRightMouseDragged, nsEvent);
            return true;
        }
        if (eventType == EventTypeRightMouseUp && _activeMouseButton == EventTypeRightMouseDown)
        {
            var target = Interlocked.Exchange(ref _activeMouseTarget, IntPtr.Zero);
            _activeMouseButton = 0;
            try
            {
                if (target != IntPtr.Zero)
                    Native.SendVoidIntPtr(target, Native.SelRightMouseUp, nsEvent);
            }
            finally
            {
                if (target != IntPtr.Zero)
                    Native.SendVoid(target, Native.SelRelease);
            }
            return true;
        }
        if (eventType == EventTypeOtherMouseDragged && _activeMouseButton == EventTypeOtherMouseDown)
        {
            DispatchRetainedEvent(_activeMouseTarget, Native.SelOtherMouseDragged, nsEvent);
            return true;
        }
        if (eventType == EventTypeOtherMouseUp && _activeMouseButton == EventTypeOtherMouseDown)
        {
            var target = Interlocked.Exchange(ref _activeMouseTarget, IntPtr.Zero);
            _activeMouseButton = 0;
            try
            {
                if (target != IntPtr.Zero)
                    Native.SendVoidIntPtr(target, Native.SelOtherMouseUp, nsEvent);
            }
            finally
            {
                if (target != IntPtr.Zero)
                    Native.SendVoid(target, Native.SelRelease);
            }
            return true;
        }

        // If a nested modal loop (e.g. HTML <select>, CoreDrag, or native context menu) already consumed
        // the matching mouse-up, release stale capture on the next non-matching event.
        if (eventType is EventTypeLeftMouseDown or EventTypeRightMouseDown or EventTypeOtherMouseDown or EventTypeMouseMoved)
        {
            var pressed = (ulong)Native.SendNUInt(Native.NSEventClass, Native.SelPressedMouseButtons);
            if (pressed == 0)
                ClearActiveMouseTarget();
        }

        return false;
    }

    private bool TryDispatchEvent(ulong eventType, IntPtr nsEvent, CGPoint locInWindow, out bool passThroughToAvalonia)
    {
        passThroughToAvalonia = false;
        if (!_inputEnabled || Volatile.Read(ref _disposeState) != 0 || !_isActive || _containerViewHandle == IntPtr.Zero)
            return false;

        var webView = _getWebViewHandle();
        if (webView == IntPtr.Zero)
            return false;

        var avaloniaPoint = ConvertWindowPointToAvalonia(locInWindow);
        if (!ContainsTopLevelPoint(avaloniaPoint) || !_isPointTargetingWebView(avaloniaPoint))
            return false;

        // Verify WKWebView is currently attached to our underlay container before hit-testing in its coordinates
        // (guards against fullscreen video or reparenting transitions).
        if (Native.SendIntPtr(webView, Native.SelSuperview) != _containerViewHandle)
            return false;

        var ptInContainer = Native.SendCGPointCGPointIntPtr(_containerViewHandle, Native.SelConvertPointFromView, locInWindow, IntPtr.Zero);
        var hitTarget = Native.SendIntPtrCGPoint(webView, Native.SelHitTest, ptInContainer);
        if (hitTarget == IntPtr.Zero)
            hitTarget = webView;

        switch (eventType)
        {
            case EventTypeLeftMouseDown:
                EnsureWindowKeyAndFirstResponder(webView);
                SetActiveMouseTarget(hitTarget, EventTypeLeftMouseDown);
                DispatchRetainedEvent(hitTarget, Native.SelMouseDown, nsEvent);
                return true;

            case EventTypeRightMouseDown:
                EnsureWindowKeyAndFirstResponder(webView);
                SetActiveMouseTarget(hitTarget, EventTypeRightMouseDown);
                DispatchRetainedEvent(hitTarget, Native.SelRightMouseDown, nsEvent);
                return true;

            case EventTypeOtherMouseDown:
                EnsureWindowKeyAndFirstResponder(webView);
                SetActiveMouseTarget(hitTarget, EventTypeOtherMouseDown);
                DispatchRetainedEvent(hitTarget, Native.SelOtherMouseDown, nsEvent);
                return true;

            case EventTypeScrollWheel:
                DispatchRetainedEvent(hitTarget, Native.SelScrollWheel, nsEvent);
                return true;

            case EventTypeMouseMoved:
            {
                var wasOver = _pointerOverWebView;
                _pointerOverWebView = true;
                DispatchTrackingMouseMoved(webView, hitTarget, nsEvent, locInWindow, entering: !wasOver);
                // Let the single transition event reach Avalonia so overlay buttons clear :pointerover,
                // then consume subsequent moves so Avalonia does not overwrite WKWebView's cursor.
                passThroughToAvalonia = !wasOver;
                return true;
            }

            case EventTypeMagnify:
                DispatchRetainedEvent(hitTarget, Native.SelMagnifyWithEvent, nsEvent);
                return true;

            case EventTypeSmartMagnify:
                DispatchRetainedEvent(hitTarget, Native.SelSmartMagnifyWithEvent, nsEvent);
                return true;

            case EventTypeBeginGesture:
                DispatchRetainedEvent(hitTarget, Native.SelBeginGestureWithEvent, nsEvent);
                return true;

            case EventTypeEndGesture:
                DispatchRetainedEvent(hitTarget, Native.SelEndGestureWithEvent, nsEvent);
                return true;

            default:
                return false;
        }
    }

    private void EnsureWindowKeyAndFirstResponder(IntPtr webView)
    {
        if (!Native.SendBool(_windowHandle, Native.SelIsKeyWindow))
            Native.SendVoidIntPtr(_windowHandle, Native.SelMakeKeyAndOrderFront, IntPtr.Zero);
        _ = Native.SendBoolIntPtr(_windowHandle, Native.SelMakeFirstResponder, webView);
    }

    private void RestoreAvnViewFirstResponderIfOwned() =>
        MacOSNativeWebViewHost.RestoreAvaloniaFocus(_getWebViewHandle(), _windowHandle, _avnViewHandle);

    private void DispatchTrackingMouseMoved(IntPtr webView, IntPtr fallbackTarget, IntPtr nsEvent, CGPoint locInWindow, bool entering)
    {
        // Modern WebKit handles hover (:hover, DOM mousemove, tooltips, link previews, and NSCursor
        // updates) on WKWebView's NSTrackingArea owner (WKMouseTrackingObserver) rather than on
        // -[WKWebView mouseMoved:]. Dispatch to tracking-area owners via public AppKit APIs.
        var dispatched = false;
        var trackingAreas = Native.SendIntPtr(webView, Native.SelTrackingAreas);
        if (trackingAreas != IntPtr.Zero)
        {
            var count = Native.SendNUInt(trackingAreas, Native.SelCount);
            IntPtr lastOwner = IntPtr.Zero;
            IntPtr enterEvent = IntPtr.Zero;
            for (nuint i = 0; i < count; i++)
            {
                var area = Native.SendIntPtrNUInt(trackingAreas, Native.SelObjectAtIndex, i);
                if (area == IntPtr.Zero)
                    continue;

                var options = (ulong)Native.SendNUInt(area, Native.SelOptions);
                if ((options & TrackingMouseMoved) == 0)
                    continue;

                var owner = Native.SendIntPtr(area, Native.SelOwner);
                if (owner == IntPtr.Zero || owner == lastOwner)
                    continue;
                lastOwner = owner;

                if (entering && Native.SendBoolIntPtr(owner, Native.SelRespondsToSelector, Native.SelMouseEntered))
                {
                    if (enterEvent == IntPtr.Zero)
                        enterEvent = CreateSyntheticEnterExitEvent(EventTypeMouseEntered, locInWindow, nsEvent);
                    if (enterEvent != IntPtr.Zero)
                        DispatchRetainedEvent(owner, Native.SelMouseEntered, enterEvent);
                }

                if (Native.SendBoolIntPtr(owner, Native.SelRespondsToSelector, Native.SelMouseMoved))
                {
                    DispatchRetainedEvent(owner, Native.SelMouseMoved, nsEvent);
                    dispatched = true;
                }
            }
        }

        if (!dispatched)
            DispatchRetainedEvent(fallbackTarget, Native.SelMouseMoved, nsEvent);
    }

    private void DispatchTrackingMouseExited(CGPoint locInWindow, IntPtr sourceEvent)
    {
        if (!_pointerOverWebView)
            return;

        _pointerOverWebView = false;
        if (Volatile.Read(ref _disposeState) != 0 || !Native.IsMainThread() || _windowHandle == IntPtr.Zero)
            return;

        var webView = _getWebViewHandle();
        if (webView == IntPtr.Zero)
            return;

        var trackingAreas = Native.SendIntPtr(webView, Native.SelTrackingAreas);
        if (trackingAreas == IntPtr.Zero)
            return;

        var count = Native.SendNUInt(trackingAreas, Native.SelCount);
        IntPtr lastOwner = IntPtr.Zero;
        IntPtr exitEvent = IntPtr.Zero;
        for (nuint i = 0; i < count; i++)
        {
            var area = Native.SendIntPtrNUInt(trackingAreas, Native.SelObjectAtIndex, i);
            if (area == IntPtr.Zero)
                continue;

            var options = (ulong)Native.SendNUInt(area, Native.SelOptions);
            if ((options & (TrackingMouseMoved | TrackingMouseEnteredAndExited)) == 0)
                continue;

            var owner = Native.SendIntPtr(area, Native.SelOwner);
            if (owner == IntPtr.Zero || owner == lastOwner)
                continue;
            lastOwner = owner;

            if (Native.SendBoolIntPtr(owner, Native.SelRespondsToSelector, Native.SelMouseExited))
            {
                if (exitEvent == IntPtr.Zero)
                    exitEvent = CreateSyntheticEnterExitEvent(EventTypeMouseExited, locInWindow, sourceEvent);
                if (exitEvent != IntPtr.Zero)
                    DispatchRetainedEvent(owner, Native.SelMouseExited, exitEvent);
            }
        }
    }

    private IntPtr CreateSyntheticEnterExitEvent(ulong eventType, CGPoint locInWindow, IntPtr sourceEvent)
    {
        if (_windowHandle == IntPtr.Zero)
            return IntPtr.Zero;

        var modifierFlags = sourceEvent != IntPtr.Zero
            ? Native.SendNUInt(sourceEvent, Native.SelModifierFlags)
            : (nuint)0;
        var timestamp = sourceEvent != IntPtr.Zero
            ? Native.SendDouble(sourceEvent, Native.SelTimestamp)
            : 0d;
        var windowNumber = Native.SendNInt(_windowHandle, Native.SelWindowNumber);
        return Native.SendEnterExitEvent(
            Native.NSEventClass,
            Native.SelEnterExitEvent,
            (nuint)eventType,
            locInWindow,
            modifierFlags,
            timestamp,
            windowNumber,
            IntPtr.Zero,
            0,
            0,
            IntPtr.Zero);
    }

    private static void DispatchRetainedEvent(IntPtr target, IntPtr selector, IntPtr nsEvent)
    {
        if (target == IntPtr.Zero)
            return;

        var retained = Native.SendIntPtr(target, Native.SelRetain);
        try
        {
            Native.SendVoidIntPtr(retained, selector, nsEvent);
        }
        finally
        {
            Native.SendVoid(retained, Native.SelRelease);
        }
    }

    private static bool AreClose(CGRect a, CGRect b) =>
        Math.Abs(a.Origin.X - b.Origin.X) < 0.01 &&
        Math.Abs(a.Origin.Y - b.Origin.Y) < 0.01 &&
        Math.Abs(a.Size.Width - b.Size.Width) < 0.01 &&
        Math.Abs(a.Size.Height - b.Size.Height) < 0.01;

    private static IntPtr FindAvnView(IntPtr contentView)
    {
        var subviews = Native.SendIntPtr(contentView, Native.SelSubviews);
        if (subviews == IntPtr.Zero)
            return IntPtr.Zero;

        var count = Native.SendNUInt(subviews, Native.SelCount);
        for (var i = count; i > 0; i--)
        {
            var subview = Native.SendIntPtrNUInt(subviews, Native.SelObjectAtIndex, i - 1);
            if (subview == IntPtr.Zero)
                continue;

            var namePtr = Native.object_getClassName(subview);
            var className = namePtr != IntPtr.Zero ? Marshal.PtrToStringUTF8(namePtr) : null;
            if (string.Equals(className, "AvnView", StringComparison.Ordinal))
                return subview;
        }

        return IntPtr.Zero;
    }

    internal readonly record struct UnderlayGeometry(
        double ContainerTopLevelX,
        double ContainerTopLevelY,
        double ContainerWidth,
        double ContainerHeight,
        double ChildOffsetX,
        double ChildOffsetY,
        double ChildWidth,
        double ChildHeight);

    /// <summary>
    /// Coordinates a single shared AppKit <c>NSEvent</c> local monitor per <c>NSWindow</c> across
    /// all active <see cref="MacOSUnderlayHost"/> instances in that window. Prevents duplicate monitors,
    /// clears hover/capture on sibling hosts, passes through modal sheets/dialogs and nested AppKit
    /// tracking loops (drag-and-drop, menus, popups), and detects overlapping underlay bounds.
    /// </summary>
    private sealed class WindowEventRouter
    {
        private static readonly Dictionary<IntPtr, WindowEventRouter> Routers = [];

        private readonly IntPtr _windowHandle;
        private readonly IntPtr _avnViewHandle;
        private readonly List<MacOSUnderlayHost> _hosts = [];
        private IntPtr _eventMonitorToken;
        private EventMonitorContext? _monitorContext;
        private MacOSUnderlayHost? _nativeScrollTarget;
        private bool _hitTestHookInstalled;
        private int _dispatchDepth;
        private int _nestedEventCount;

        private WindowEventRouter(IntPtr windowHandle, IntPtr avnViewHandle)
        {
            _windowHandle = windowHandle;
            _avnViewHandle = avnViewHandle;
        }

        public static void Register(IntPtr windowHandle, MacOSUnderlayHost host)
        {
            if (!Routers.TryGetValue(windowHandle, out var router))
            {
                router = new WindowEventRouter(windowHandle, host._avnViewHandle);
                Routers[windowHandle] = router;
            }

            if (!router._hosts.Contains(host))
                router._hosts.Add(host);

            if (!router._hitTestHookInstalled && router._avnViewHandle != IntPtr.Zero)
                router._hitTestHookInstalled = AvnViewHitTestBridge.Register(router._avnViewHandle, router);

            router.EnsureMonitorInstalled();
        }

        public static void Unregister(IntPtr windowHandle, MacOSUnderlayHost host)
        {
            if (!Routers.TryGetValue(windowHandle, out var router))
                return;

            router._hosts.Remove(host);
            if (ReferenceEquals(router._nativeScrollTarget, host))
                router._nativeScrollTarget = null;
            if (router._hosts.Count == 0)
            {
                if (router._hitTestHookInstalled && router._avnViewHandle != IntPtr.Zero)
                {
                    AvnViewHitTestBridge.Unregister(router._avnViewHandle, router);
                    router._hitTestHookInstalled = false;
                }
                router.RemoveMonitor();
                Routers.Remove(windowHandle);
            }
        }

        public bool ShouldPassThroughAvnHitTest(IntPtr avnView, CGPoint pointInSuperview)
        {
            if (_hosts.Count == 0 || avnView != _avnViewHandle)
                return false;

            if (!Native.SendBool(_windowHandle, Native.SelIsVisible) ||
                Native.SendIntPtr(_windowHandle, Native.SelAttachedSheet) != IntPtr.Zero)
            {
                return false;
            }

            var nsApp = Native.SendIntPtr(Native.NSApplicationClass, Native.SelSharedApplication);
            if (nsApp != IntPtr.Zero)
            {
                var modalWindow = Native.SendIntPtr(nsApp, Native.SelModalWindow);
                if (modalWindow != IntPtr.Zero && modalWindow != _windowHandle)
                    return false;
            }

            var superview = Native.SendIntPtr(avnView, Native.SelSuperview);
            var ptInAvn = superview != IntPtr.Zero
                ? Native.SendCGPointCGPointIntPtr(avnView, Native.SelConvertPointFromView, pointInSuperview, superview)
                : pointInSuperview;

            for (var i = 0; i < _hosts.Count; i++)
            {
                var host = _hosts[i];
                var avaloniaPoint = new Point(
                    ptInAvn.X,
                    host._avnViewIsFlipped ? ptInAvn.Y : host._getClientHeight() - ptInAvn.Y);
                if (host.ShouldPassThroughHitTest(avaloniaPoint))
                    return true;
            }

            return false;
        }

        public static bool HasOverlappingActiveSibling(IntPtr windowHandle, MacOSUnderlayHost self, Rect candidateBounds)
        {
            if (!Routers.TryGetValue(windowHandle, out var router))
                return false;

            for (var i = 0; i < router._hosts.Count; i++)
            {
                var other = router._hosts[i];
                if (ReferenceEquals(other, self) || !other.IsActive)
                    continue;

                var overlap = other._lastContainerBoundsInTopLevel.Intersect(candidateBounds);
                if (overlap.Width > 0d && overlap.Height > 0d)
                    return true;
            }

            return false;
        }

        private void EnsureMonitorInstalled()
        {
            if (_eventMonitorToken != IntPtr.Zero || !Native.IsMainThread())
                return;

            var context = new EventMonitorContext(this);
            var gcHandle = GCHandle.Alloc(context);
            context.ManagedHandle = gcHandle;
            var block = EventMonitorBlockBridge.Create(gcHandle);
            if (block == IntPtr.Zero)
            {
                context.DisposeManagedState();
                return;
            }

            var installed = false;
            try
            {
                var token = Native.SendIntPtrUInt64IntPtr(
                    Native.NSEventClass,
                    Native.SelAddLocalMonitorForEventsMatchingMaskHandler,
                    MonitoredEventMask,
                    block);
                if (token != IntPtr.Zero)
                {
                    _eventMonitorToken = token;
                    _monitorContext = context;
                    installed = true;
                }
            }
            finally
            {
                EventMonitorBlockBridge.Release(block);
                if (!installed)
                    context.Deactivate();
            }
        }

        private void RemoveMonitor()
        {
            var token = _eventMonitorToken;
            _eventMonitorToken = IntPtr.Zero;
            if (_monitorContext is { } ctx)
            {
                ctx.Deactivate();
                _monitorContext = null;
            }

            if (token != IntPtr.Zero && Native.IsMainThread())
                Native.SendVoidIntPtr(Native.NSEventClass, Native.SelRemoveMonitor, token);
        }

        public IntPtr HandleLocalEvent(IntPtr nsEvent)
        {
            if (nsEvent == IntPtr.Zero || _hosts.Count == 0)
                return nsEvent;

            // Pass through during nested AppKit tracking loops (CoreDrag, NSMenu, <select> popups).
            if (_dispatchDepth > 0)
            {
                _nestedEventCount++;
                return nsEvent;
            }

            if (Native.SendIntPtr(nsEvent, Native.SelWindow) != _windowHandle)
                return nsEvent;

            // Never intercept behind modal sheets, app-modal dialogs, or hidden windows.
            if (!Native.SendBool(_windowHandle, Native.SelIsVisible) ||
                Native.SendIntPtr(_windowHandle, Native.SelAttachedSheet) != IntPtr.Zero)
            {
                return nsEvent;
            }

            var nsApp = Native.SendIntPtr(Native.NSApplicationClass, Native.SelSharedApplication);
            if (nsApp != IntPtr.Zero)
            {
                var modalWindow = Native.SendIntPtr(nsApp, Native.SelModalWindow);
                if (modalWindow != IntPtr.Zero && modalWindow != _windowHandle)
                    return nsEvent;
            }

            var eventType = (ulong)Native.SendNUInt(nsEvent, Native.SelType);

            _dispatchDepth++;
            try
            {
                // AvnViewHitTestBridge handles public -[AvnView hitTest:] queries (such as NSTrackingArea /
                // WKMouseTrackingObserver hover & cursor updates), while NSWindow.sendEvent: on macOS can
                // bypass dynamically added hitTest: on an already-created AvnView. Route mouse, scroll,
                // and gesture events through the local monitor so clicks, focus, typing, and drags always
                // reach WKWebView reliably.
                // First give any host holding an active drag capture the chance to handle Dragged/Up.
                for (var i = 0; i < _hosts.Count; i++)
                {
                    var host = _hosts[i];
                    if (host.HasActiveCapture && host.TryHandleCapturedEvent(eventType, nsEvent))
                    {
                        host.NotifyNativeActivity();
                        return IntPtr.Zero;
                    }
                }

                var locInWindow = Native.SendCGPoint(nsEvent, Native.SelLocationInWindow);
                if (eventType == EventTypeScrollWheel && TryHandleBlockedScroll(nsEvent, locInWindow))
                    return IntPtr.Zero;

                MacOSUnderlayHost? handledBy = null;
                var passThrough = false;
                var nestedBefore = _nestedEventCount;

                for (var i = 0; i < _hosts.Count; i++)
                {
                    var host = _hosts[i];
                    if (host.TryDispatchEvent(eventType, nsEvent, locInWindow, out passThrough))
                    {
                        handledBy = host;
                        break;
                    }
                }

                if (handledBy is not null)
                {
                    if (_nestedEventCount != nestedBefore &&
                        eventType is EventTypeLeftMouseDown or EventTypeRightMouseDown or EventTypeOtherMouseDown &&
                        (ulong)Native.SendNUInt(Native.NSEventClass, Native.SelPressedMouseButtons) == 0)
                    {
                        // A nested modal loop (e.g. HTML <select>, CoreDrag, or native context menu)
                        // already consumed the matching mouse-up inside mouseDown:.
                        handledBy.ClearActiveMouseTarget();
                    }

                    if (eventType == EventTypeScrollWheel)
                    {
                        var phase = Native.SendNUInt(nsEvent, Native.SelPhase);
                        var momentum = Native.SendNUInt(nsEvent, Native.SelMomentumPhase);
                        _nativeScrollTarget = IsScrollGestureTerminal(phase, momentum) ? null : handledBy;
                    }

                    handledBy.NotifyNativeActivity();

                    // Clear stale hover/capture on sibling hosts in the same window.
                    for (var i = 0; i < _hosts.Count; i++)
                    {
                        var other = _hosts[i];
                        if (!ReferenceEquals(other, handledBy))
                            other.ResetHoverAndCapture();
                    }

                    return passThrough ? nsEvent : IntPtr.Zero;
                }

                if (eventType == EventTypeScrollWheel)
                    _nativeScrollTarget = null;

                // Event targets Avalonia UI (overlay, toolbar, tab, etc.): clear WebView hover state
                // and restore AvnView firstResponder on clicks if any WebView currently owns focus.
                var isMouseDown = eventType is EventTypeLeftMouseDown or EventTypeRightMouseDown or EventTypeOtherMouseDown;
                for (var i = _hosts.Count - 1; i >= 0; i--)
                {
                    if (i >= _hosts.Count)
                        continue;

                    var host = _hosts[i];
                    if (isMouseDown)
                    {
                        host.ClearActiveMouseTarget();
                        host.RestoreAvnViewFirstResponderIfOwned();
                    }
                    else if (eventType is EventTypeMouseMoved or EventTypeMouseExited && host._pointerOverWebView)
                    {
                        if (eventType == EventTypeMouseMoved ||
                            !host.ContainsTopLevelPoint(host.ConvertWindowPointToAvalonia(locInWindow)))
                        {
                            host.DispatchTrackingMouseExited(locInWindow, nsEvent);
                        }
                    }
                }

                return nsEvent;
            }
            finally
            {
                _dispatchDepth--;
            }
        }

        private bool TryHandleBlockedScroll(IntPtr nsEvent, CGPoint locInWindow)
        {
            var phase = Native.SendNUInt(nsEvent, Native.SelPhase);
            var momentum = Native.SendNUInt(nsEvent, Native.SelMomentumPhase);
            if (IsScrollGestureStart(phase, momentum))
                _nativeScrollTarget = null;

            // AppKit binds the whole trackpad gesture to its original target. Drop events for a
            // WebView gesture interrupted by an overlay, including its momentum continuation.
            if (_nativeScrollTarget is { _inputEnabled: false })
            {
                if (IsScrollGestureTerminal(phase, momentum))
                    _nativeScrollTarget = null;
                return true;
            }

            for (var i = 0; i < _hosts.Count; i++)
            {
                var host = _hosts[i];
                if (!host._inputEnabled &&
                    host._avnViewHandle != IntPtr.Zero &&
                    host.ContainsTopLevelPoint(host.ConvertWindowPointToAvalonia(locInWindow)))
                {
                    // If another native NSView / NativeControlHost sits above AvnView at this point,
                    // let AppKit deliver the wheel event to it rather than hijacking it to AvnView.
                    if (IsOtherNativeViewHitAboveAvnView(host, locInWindow))
                        return false;

                    // A fresh wheel event still belongs to the prompt. Dispatch it to Avalonia
                    // directly so AppKit cannot hit-test into the visible native underlay.
                    DispatchRetainedEvent(host._avnViewHandle, Native.SelScrollWheel, nsEvent);
                    return true;
                }
            }

            return false;
        }

        private static bool IsOtherNativeViewHitAboveAvnView(MacOSUnderlayHost host, CGPoint locInWindow)
        {
            if (host._contentViewHandle == IntPtr.Zero)
                return false;

            var superview = Native.SendIntPtr(host._contentViewHandle, Native.SelSuperview);
            var hitPoint = superview != IntPtr.Zero
                ? Native.SendCGPointCGPointIntPtr(superview, Native.SelConvertPointFromView, locInWindow, IntPtr.Zero)
                : locInWindow;
            var hitView = Native.SendIntPtrCGPoint(host._contentViewHandle, Native.SelHitTest, hitPoint);
            if (hitView == IntPtr.Zero ||
                hitView == host._avnViewHandle ||
                hitView == host._contentViewHandle ||
                IsDescendantOrSelf(hitView, host._containerViewHandle))
            {
                return false;
            }

            return true;
        }

        private static bool IsDescendantOrSelf(IntPtr view, IntPtr ancestor)
        {
            if (view == IntPtr.Zero || ancestor == IntPtr.Zero)
                return false;

            for (var current = view; current != IntPtr.Zero; current = Native.SendIntPtr(current, Native.SelSuperview))
            {
                if (current == ancestor)
                    return true;
            }

            return false;
        }
    }

    /// <summary>
    /// Hooks <c>-[AvnView hitTest:]</c> per class so AppKit hit-tests natively through Avalonia's
    /// transparent <c>AvnView</c> into <c>WKWebView</c> below it whenever Avalonia's visual tree
    /// resolves the point to an enabled underlay <see cref="NativeWebView"/> rather than an overlay.
    /// This enables native <c>WKMouseTrackingObserver</c> hover, CSS <c>:hover</c>, link previews,
    /// and native <c>NSCursor</c> updates (pointing hand, I-beam, custom CSS cursors).
    /// </summary>
    private static unsafe class AvnViewHitTestBridge
    {
        private readonly record struct HookedClass(IntPtr SuperClass, IntPtr OriginalImp, bool UsesSuper);

        private static readonly object Lock = new();
        private static readonly Dictionary<IntPtr, HookedClass> HookedClasses = [];
        private static readonly ConcurrentDictionary<IntPtr, WindowEventRouter> RoutersByAvnView = new();
        private static readonly IntPtr CallbackImp = (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, IntPtr, CGPoint, IntPtr>)&HitTestCallback;

        [ThreadStatic]
        private static int t_hitTestDepth;

        [ThreadStatic]
        private static IntPtr t_activeHookSelf;

        [ThreadStatic]
        private static IntPtr t_activeHookClass;

        public static bool Register(IntPtr avnViewHandle, WindowEventRouter router)
        {
            if (avnViewHandle == IntPtr.Zero || !Native.IsMainThread())
                return false;

            var cls = Native.object_getClass(avnViewHandle);
            if (cls == IntPtr.Zero)
                return false;

            lock (Lock)
            {
                if (!HookedClasses.ContainsKey(cls) &&
                    Native.class_getMethodImplementation(cls, Native.SelHitTest) != CallbackImp)
                {
                    var superClass = Native.class_getSuperclass(cls);
                    if (superClass == IntPtr.Zero)
                        return false;

                    // Use class_addMethod first so we NEVER overwrite NSView's hitTest: if AvnView
                    // inherits it from NSView.
                    if (Native.class_addMethod(cls, Native.SelHitTest, CallbackImp, "@@:{CGPoint=dd}") != 0)
                    {
                        HookedClasses[cls] = new HookedClass(superClass, IntPtr.Zero, UsesSuper: true);
                    }
                    else
                    {
                        var method = Native.class_getInstanceMethod(cls, Native.SelHitTest);
                        if (method == IntPtr.Zero)
                            return false;

                        var originalImp = Native.method_setImplementation(method, CallbackImp);
                        if (originalImp == IntPtr.Zero || originalImp == CallbackImp)
                            return false;

                        HookedClasses[cls] = new HookedClass(superClass, originalImp, UsesSuper: false);
                    }
                }
            }

            RoutersByAvnView[avnViewHandle] = router;
            return true;
        }

        public static void Unregister(IntPtr avnViewHandle, WindowEventRouter router)
        {
            if (avnViewHandle != IntPtr.Zero)
                RoutersByAvnView.TryRemove(new KeyValuePair<IntPtr, WindowEventRouter>(avnViewHandle, router));
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static IntPtr HitTestCallback(IntPtr self, IntPtr selector, CGPoint pointInSuperview)
        {
            var isSuperDispatch = t_activeHookSelf == self && t_activeHookClass != IntPtr.Zero;
            var startClass = isSuperDispatch
                ? Native.class_getSuperclass(t_activeHookClass)
                : Native.object_getClass(self);

            HookedClass hook = default;
            var hookedClass = IntPtr.Zero;
            lock (Lock)
            {
                for (var cls = startClass; cls != IntPtr.Zero; cls = Native.class_getSuperclass(cls))
                {
                    if (HookedClasses.TryGetValue(cls, out hook))
                    {
                        hookedClass = cls;
                        // Skip chained UsesSuper hooks (e.g. a KVO subclass hooked before its superclass)
                        // so we dispatch to an unhooked superclass or original IMP instead of recursing.
                        while (hook.UsesSuper && HookedClasses.TryGetValue(hook.SuperClass, out var superHook))
                        {
                            hookedClass = hook.SuperClass;
                            hook = superHook;
                        }
                        break;
                    }
                }
            }

            IntPtr originalResult;
            if (hookedClass == IntPtr.Zero)
            {
                var fallbackSuper = startClass != IntPtr.Zero ? Native.class_getSuperclass(startClass) : IntPtr.Zero;
                if (fallbackSuper == IntPtr.Zero)
                    return IntPtr.Zero;

                var super = new Native.ObjCSuper(self, fallbackSuper);
                return Native.objc_msgSendSuper_IntPtr_CGPoint(ref super, selector, pointInSuperview);
            }

            var prevSelf = t_activeHookSelf;
            var prevClass = t_activeHookClass;
            t_activeHookSelf = self;
            t_activeHookClass = hookedClass;
            try
            {
                if (hook.UsesSuper)
                {
                    var super = new Native.ObjCSuper(self, hook.SuperClass);
                    originalResult = Native.objc_msgSendSuper_IntPtr_CGPoint(ref super, selector, pointInSuperview);
                }
                else
                {
                    originalResult = ((delegate* unmanaged[Cdecl]<IntPtr, IntPtr, CGPoint, IntPtr>)hook.OriginalImp)(
                        self,
                        selector,
                        pointInSuperview);
                }
            }
            finally
            {
                t_activeHookSelf = prevSelf;
                t_activeHookClass = prevClass;
            }

            // Never suppress hit-testing during an inner [super hitTest:] dispatch, on native child views
            // sitting above AvnView, or when outside AvnView.
            if (isSuperDispatch || originalResult != self || t_hitTestDepth > 0 || !Native.IsMainThread())
                return originalResult;

            if (!RoutersByAvnView.TryGetValue(self, out var router))
                return originalResult;

            t_hitTestDepth++;
            try
            {
                return router.ShouldPassThroughAvnHitTest(self, pointInSuperview)
                    ? IntPtr.Zero
                    : originalResult;
            }
            catch
            {
                return originalResult;
            }
            finally
            {
                t_hitTestDepth--;
            }
        }
    }

    private sealed class EventMonitorContext(WindowEventRouter owner)
    {
        private WindowEventRouter? _owner = owner;
        private int _nativeRefCount;
        private int _disposed;

        public GCHandle ManagedHandle { get; set; }

        public IntPtr Invoke(IntPtr nsEvent)
        {
            var owner = Volatile.Read(ref _owner);
            return owner is not null ? owner.HandleLocalEvent(nsEvent) : nsEvent;
        }

        public void Deactivate()
        {
            Volatile.Write(ref _owner, null);
            if (Volatile.Read(ref _nativeRefCount) == 0)
                DisposeManagedState();
        }

        public void AddNativeOwnership() => Interlocked.Increment(ref _nativeRefCount);

        public void ReleaseNativeOwnership()
        {
            if (Interlocked.Decrement(ref _nativeRefCount) == 0 && Volatile.Read(ref _owner) is null)
                DisposeManagedState();
        }

        public void DisposeManagedState()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            if (ManagedHandle.IsAllocated)
                ManagedHandle.Free();
        }
    }

    private static unsafe class EventMonitorBlockBridge
    {
        private const int BlockHasCopyDispose = 1 << 25;
        private const int BlockHasSignature = 1 << 30;
        private const int RtldDefault = -2;

        private static readonly HandlerDelegate HandlerCallback = Handle;
        private static readonly CopyDelegate CopyCallback = Copy;
        private static readonly DisposeDelegate DisposeCallback = Dispose;
        private static readonly Lazy<IntPtr> DescriptorHandle = new(CreateDescriptor);
        private static readonly Lazy<IntPtr> StackBlockClass = new(() => dlsym(new IntPtr(RtldDefault), "_NSConcreteStackBlock"));

        public static IntPtr Create(GCHandle contextHandle)
        {
            var isa = StackBlockClass.Value;
            if (isa == IntPtr.Zero)
                return IntPtr.Zero;

            var literal = new EventMonitorBlockLiteral
            {
                Isa = isa,
                Flags = BlockHasCopyDispose | BlockHasSignature,
                Reserved = 0,
                Invoke = Marshal.GetFunctionPointerForDelegate(HandlerCallback),
                Descriptor = DescriptorHandle.Value,
                ContextHandle = GCHandle.ToIntPtr(contextHandle),
            };

            return Block_copy((IntPtr)(&literal));
        }

        public static void Release(IntPtr block)
        {
            if (block != IntPtr.Zero)
                Block_release(block);
        }

        private static IntPtr Handle(IntPtr block, IntPtr nsEvent)
        {
            try
            {
                return TryGetContext(block)?.Invoke(nsEvent) ?? nsEvent;
            }
            catch
            {
                // Exceptions must never cross an Objective-C block ABI boundary.
                return nsEvent;
            }
        }

        private static void Copy(IntPtr destination, IntPtr source)
        {
            _ = source;
            try
            {
                TryGetContext(destination)?.AddNativeOwnership();
            }
            catch
            {
            }
        }

        private static void Dispose(IntPtr block)
        {
            try
            {
                TryGetContext(block)?.ReleaseNativeOwnership();
            }
            catch
            {
            }
        }

        private static EventMonitorContext? TryGetContext(IntPtr block)
        {
            if (block == IntPtr.Zero)
                return null;

            var contextHandle = ((EventMonitorBlockLiteral*)block)->ContextHandle;
            if (contextHandle == IntPtr.Zero)
                return null;

            return GCHandle.FromIntPtr(contextHandle).Target as EventMonitorContext;
        }

        private static IntPtr CreateDescriptor()
        {
            var descriptor = new BlockDescriptor
            {
                Size = (UIntPtr)Marshal.SizeOf<EventMonitorBlockLiteral>(),
                CopyHelper = Marshal.GetFunctionPointerForDelegate(CopyCallback),
                DisposeHelper = Marshal.GetFunctionPointerForDelegate(DisposeCallback),
                Signature = Marshal.StringToHGlobalAnsi("@@?@"),
            };

            var handle = Marshal.AllocHGlobal(Marshal.SizeOf<BlockDescriptor>());
            Marshal.StructureToPtr(descriptor, handle, fDeleteOld: false);
            return handle;
        }

        [DllImport("/usr/lib/libSystem.B.dylib", EntryPoint = "_Block_copy")]
        private static extern IntPtr Block_copy(IntPtr block);

        [DllImport("/usr/lib/libSystem.B.dylib", EntryPoint = "_Block_release")]
        private static extern void Block_release(IntPtr block);

        [DllImport("/usr/lib/libSystem.B.dylib")]
        private static extern IntPtr dlsym(IntPtr handle, string symbol);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate IntPtr HandlerDelegate(IntPtr block, IntPtr nsEvent);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void CopyDelegate(IntPtr destination, IntPtr source);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void DisposeDelegate(IntPtr block);

        [StructLayout(LayoutKind.Sequential)]
        private struct EventMonitorBlockLiteral
        {
            public IntPtr Isa;
            public int Flags;
            public int Reserved;
            public IntPtr Invoke;
            public IntPtr Descriptor;
            public IntPtr ContextHandle;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct BlockDescriptor
        {
            public UIntPtr Reserved;
            public UIntPtr Size;
            public IntPtr CopyHelper;
            public IntPtr DisposeHelper;
            public IntPtr Signature;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct CGPoint(double x, double y)
    {
        public readonly double X = x;
        public readonly double Y = y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct CGSize(double width, double height)
    {
        public readonly double Width = width;
        public readonly double Height = height;
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct CGRect(CGPoint origin, CGSize size)
    {
        public readonly CGPoint Origin = origin;
        public readonly CGSize Size = size;
    }

    private static class Native
    {
        public static readonly IntPtr NSViewClass = objc_getClass("NSView");
        public static readonly IntPtr NSEventClass = objc_getClass("NSEvent");
        public static readonly IntPtr NSApplicationClass = objc_getClass("NSApplication");

        public static readonly IntPtr SelAlloc = sel_registerName("alloc");
        public static readonly IntPtr SelRetain = sel_registerName("retain");
        public static readonly IntPtr SelRelease = sel_registerName("release");
        public static readonly IntPtr SelInitWithFrame = sel_registerName("initWithFrame:");
        public static readonly IntPtr SelRespondsToSelector = sel_registerName("respondsToSelector:");
        public static readonly IntPtr SelContentView = sel_registerName("contentView");
        public static readonly IntPtr SelSuperview = sel_registerName("superview");
        public static readonly IntPtr SelSubviews = sel_registerName("subviews");
        public static readonly IntPtr SelCount = sel_registerName("count");
        public static readonly IntPtr SelObjectAtIndex = sel_registerName("objectAtIndex:");
        public static readonly IntPtr SelSetWantsLayer = sel_registerName("setWantsLayer:");
        public static readonly IntPtr SelSetClipsToBounds = sel_registerName("setClipsToBounds:");
        public static readonly IntPtr SelLayer = sel_registerName("layer");
        public static readonly IntPtr SelSetMasksToBounds = sel_registerName("setMasksToBounds:");
        public static readonly IntPtr SelSetHidden = sel_registerName("setHidden:");
        public static readonly IntPtr SelSetFrame = sel_registerName("setFrame:");
        public static readonly IntPtr SelIsFlipped = sel_registerName("isFlipped");
        public static readonly IntPtr SelIsVisible = sel_registerName("isVisible");
        public static readonly IntPtr SelOcclusionState = sel_registerName("occlusionState");
        public static readonly IntPtr SelIsKeyWindow = sel_registerName("isKeyWindow");
        public static readonly IntPtr SelMakeKeyAndOrderFront = sel_registerName("makeKeyAndOrderFront:");
        public static readonly IntPtr SelAttachedSheet = sel_registerName("attachedSheet");
        public static readonly IntPtr SelSharedApplication = sel_registerName("sharedApplication");
        public static readonly IntPtr SelModalWindow = sel_registerName("modalWindow");
        public static readonly IntPtr SelConvertPointFromView = sel_registerName("convertPoint:fromView:");
        public static readonly IntPtr SelAddSubviewPositionedRelativeTo = sel_registerName("addSubview:positioned:relativeTo:");
        public static readonly IntPtr SelRemoveFromSuperview = sel_registerName("removeFromSuperview");
        public static readonly IntPtr SelAddLocalMonitorForEventsMatchingMaskHandler = sel_registerName("addLocalMonitorForEventsMatchingMask:handler:");
        public static readonly IntPtr SelRemoveMonitor = sel_registerName("removeMonitor:");
        public static readonly IntPtr SelWindow = sel_registerName("window");
        public static readonly IntPtr SelWindowNumber = sel_registerName("windowNumber");
        public static readonly IntPtr SelType = sel_registerName("type");
        public static readonly IntPtr SelModifierFlags = sel_registerName("modifierFlags");
        public static readonly IntPtr SelTimestamp = sel_registerName("timestamp");
        public static readonly IntPtr SelLocationInWindow = sel_registerName("locationInWindow");
        public static readonly IntPtr SelTrackingAreas = sel_registerName("trackingAreas");
        public static readonly IntPtr SelOptions = sel_registerName("options");
        public static readonly IntPtr SelOwner = sel_registerName("owner");
        public static readonly IntPtr SelEnterExitEvent = sel_registerName("enterExitEventWithType:location:modifierFlags:timestamp:windowNumber:context:eventNumber:trackingNumber:userData:");
        public static readonly IntPtr SelHitTest = sel_registerName("hitTest:");
        public static readonly IntPtr SelInvalidateCursorRectsForView = sel_registerName("invalidateCursorRectsForView:");
        public static readonly IntPtr SelMakeFirstResponder = sel_registerName("makeFirstResponder:");
        public static readonly IntPtr SelMouseDown = sel_registerName("mouseDown:");
        public static readonly IntPtr SelMouseUp = sel_registerName("mouseUp:");
        public static readonly IntPtr SelMouseDragged = sel_registerName("mouseDragged:");
        public static readonly IntPtr SelRightMouseDown = sel_registerName("rightMouseDown:");
        public static readonly IntPtr SelRightMouseUp = sel_registerName("rightMouseUp:");
        public static readonly IntPtr SelRightMouseDragged = sel_registerName("rightMouseDragged:");
        public static readonly IntPtr SelOtherMouseDown = sel_registerName("otherMouseDown:");
        public static readonly IntPtr SelOtherMouseUp = sel_registerName("otherMouseUp:");
        public static readonly IntPtr SelOtherMouseDragged = sel_registerName("otherMouseDragged:");
        public static readonly IntPtr SelMouseMoved = sel_registerName("mouseMoved:");
        public static readonly IntPtr SelMouseEntered = sel_registerName("mouseEntered:");
        public static readonly IntPtr SelMouseExited = sel_registerName("mouseExited:");
        public static readonly IntPtr SelPressedMouseButtons = sel_registerName("pressedMouseButtons");
        public static readonly IntPtr SelScrollWheel = sel_registerName("scrollWheel:");
        public static readonly IntPtr SelPhase = sel_registerName("phase");
        public static readonly IntPtr SelMomentumPhase = sel_registerName("momentumPhase");
        public static readonly IntPtr SelMagnifyWithEvent = sel_registerName("magnifyWithEvent:");
        public static readonly IntPtr SelSmartMagnifyWithEvent = sel_registerName("smartMagnifyWithEvent:");
        public static readonly IntPtr SelBeginGestureWithEvent = sel_registerName("beginGestureWithEvent:");
        public static readonly IntPtr SelEndGestureWithEvent = sel_registerName("endGestureWithEvent:");

        public static bool IsMainThread() => pthread_main_np() != 0;

        [DllImport("/usr/lib/libSystem.B.dylib")]
        private static extern int pthread_main_np();

        [DllImport("/usr/lib/libobjc.A.dylib")]
        public static extern IntPtr objc_getClass(string name);

        [DllImport("/usr/lib/libobjc.A.dylib")]
        public static extern IntPtr sel_registerName(string name);

        [StructLayout(LayoutKind.Sequential)]
        public struct ObjCSuper(IntPtr receiver, IntPtr superClass)
        {
            public IntPtr Receiver = receiver;
            public IntPtr SuperClass = superClass;
        }

        [DllImport("/usr/lib/libobjc.A.dylib")]
        public static extern IntPtr object_getClassName(IntPtr obj);

        [DllImport("/usr/lib/libobjc.A.dylib")]
        public static extern IntPtr object_getClass(IntPtr obj);

        [DllImport("/usr/lib/libobjc.A.dylib")]
        public static extern IntPtr class_getSuperclass(IntPtr cls);

        [DllImport("/usr/lib/libobjc.A.dylib")]
        public static extern IntPtr class_getInstanceMethod(IntPtr cls, IntPtr selector);

        [DllImport("/usr/lib/libobjc.A.dylib")]
        public static extern IntPtr class_getMethodImplementation(IntPtr cls, IntPtr selector);

        [DllImport("/usr/lib/libobjc.A.dylib")]
        public static extern byte class_addMethod(IntPtr cls, IntPtr selector, IntPtr imp, string types);

        [DllImport("/usr/lib/libobjc.A.dylib")]
        public static extern IntPtr method_setImplementation(IntPtr method, IntPtr imp);

        [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSendSuper")]
        public static extern IntPtr objc_msgSendSuper_IntPtr_CGPoint(ref ObjCSuper super, IntPtr selector, CGPoint point);

        [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")]
        public static extern IntPtr SendIntPtr(IntPtr r, IntPtr s);

        [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")]
        public static extern nuint SendNUInt(IntPtr r, IntPtr s);

        [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")]
        public static extern nint SendNInt(IntPtr r, IntPtr s);

        [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")]
        public static extern double SendDouble(IntPtr r, IntPtr s);

        [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")]
        public static extern IntPtr SendEnterExitEvent(
            IntPtr receiver,
            IntPtr selector,
            nuint type,
            CGPoint location,
            nuint modifierFlags,
            double timestamp,
            nint windowNumber,
            IntPtr context,
            nint eventNumber,
            nint trackingNumber,
            IntPtr userData);

        [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")]
        private static extern byte objc_msgSend_Byte(IntPtr r, IntPtr s);
        public static bool SendBool(IntPtr r, IntPtr s) => objc_msgSend_Byte(r, s) != 0;

        [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")]
        private static extern byte objc_msgSend_Byte_IntPtr(IntPtr r, IntPtr s, IntPtr a);
        public static bool SendBoolIntPtr(IntPtr r, IntPtr s, IntPtr a) => objc_msgSend_Byte_IntPtr(r, s, a) != 0;

        [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")]
        public static extern IntPtr SendIntPtrNUInt(IntPtr r, IntPtr s, nuint a);

        [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")]
        public static extern IntPtr SendIntPtrCGRect(IntPtr r, IntPtr s, CGRect a);

        [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")]
        public static extern IntPtr SendIntPtrCGPoint(IntPtr r, IntPtr s, CGPoint a);

        [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")]
        public static extern IntPtr SendIntPtrUInt64IntPtr(IntPtr r, IntPtr s, ulong a, IntPtr b);

        [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")]
        public static extern CGPoint SendCGPoint(IntPtr r, IntPtr s);

        [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")]
        public static extern CGPoint SendCGPointCGPointIntPtr(IntPtr r, IntPtr s, CGPoint a, IntPtr b);

        [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")]
        public static extern void SendVoid(IntPtr r, IntPtr s);

        [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")]
        public static extern void SendVoidByte(IntPtr r, IntPtr s, byte a);

        [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")]
        public static extern void SendVoidIntPtr(IntPtr r, IntPtr s, IntPtr a);

        [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")]
        public static extern void SendVoidCGRect(IntPtr r, IntPtr s, CGRect a);

        [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")]
        public static extern void SendVoidIntPtrNIntIntPtr(IntPtr r, IntPtr s, IntPtr a, nint b, IntPtr c);
    }
}
