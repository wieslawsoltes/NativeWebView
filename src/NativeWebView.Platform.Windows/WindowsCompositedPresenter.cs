#if WINDOWS
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Platform;
using Avalonia.Rendering.Composition;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Web.WebView2.Core;
using NativeWebView.Controls;
using NativeWebView.Core;
using Windows.Graphics.Capture;
using WebView = NativeWebView.Controls.NativeWebView;
using WindowsVisual = Windows.UI.Composition.ContainerVisual;

namespace NativeWebView.Platform.Windows;

internal sealed class WindowsCompositedPresenter : INativeWebViewCompositedPresenter
{
    private const uint WmSetCursor = 0x0020;
    private const uint WmNcDestroy = 0x0082;
    private const int WmMouseMove = 0x0200;
    private const int HtClient = 1;
    private static readonly TimeSpan ResizeDelay = TimeSpan.FromMilliseconds(125);
    private static readonly TimeSpan OpacityDeviceRetention = TimeSpan.FromMilliseconds(250);

    private readonly WindowsNativeWebViewBackend _backend;
    private readonly WebView _owner;
    private readonly TopLevel _topLevel;
    private readonly WindowSubclassProc _cursorSubclass;
    private readonly Action _applyUpdatesAction;
    private readonly Action _updatePopupPositionAction;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly TaskCompletionSource? _initialModeApplied;
    private readonly List<Visual> _visibilityAncestors = [];
    private ICompositionGpuInterop? _interop;
    private D3D11CaptureDevice? _device;
    private CompositionDrawingSurface? _surface;
    private CompositionSurfaceVisual? _surfaceVisual;
    private WindowsCompositedCapture? _capture;
    private WindowsAngleCompositedCapture? _angleCapture;
    private WindowsVisual? _browserVisual;
    private CoreWebView2CompositionController? _controller;
    private nint _cursorWindow;
    private PixelSize _browserSize;
    private double _browserScale;
    private Rect? _effectiveViewport;
    private DispatcherTimer? _resizeTimer;
    private IDisposable? _idleDeviceRelease;
    private (PixelSize Size, double Scale)? _pendingResize;
    private bool _angleZeroCopyUnavailable;
    private bool _updatePending;
    private bool _updateRunning;
    private bool _positionUpdatePending;
    private bool _browserCursorApplied;
    private volatile bool _disposed;
    private string? _failure;

    public WindowsCompositedPresenter(WindowsNativeWebViewBackend backend, WebView owner)
    {
        _backend = backend;
        _owner = owner;
        if (owner.RenderMode == NativeWebViewRenderMode.Composited)
            _initialModeApplied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _topLevel = TopLevel.GetTopLevel(owner) ?? throw new InvalidOperationException("WebView has no top-level window.");
        _cursorSubclass = OnCursorWindowMessage;
        _applyUpdatesAction = () => _ = ApplyUpdatesAsync();
        _updatePopupPositionAction = OnDeferredPopupPositionUpdate;
        _topLevel.ScalingChanged += OnScalingChanged;
        if (_topLevel is WindowBase window)
            window.PositionChanged += OnWindowPositionChanged;
        for (Visual? visual = owner; visual is not null; visual = visual.GetVisualParent())
        {
            visual.PropertyChanged += OnVisibilityChanged;
            _visibilityAncestors.Add(visual);
        }
        owner.EffectiveViewportChanged += OnEffectiveViewportChanged;
        owner.LayoutUpdated += OnLayoutUpdated;
        owner.PointerPressed += OnPointerPressed;
        owner.PointerReleased += OnPointerReleased;
        owner.PointerMoved += OnPointerMoved;
        owner.PointerExited += OnPointerExited;
        owner.PointerWheelChanged += OnPointerWheelChanged;
    }

    public bool IsSupported => !_disposed && _interop is { IsLost: false };
    public bool IsComposited => !_disposed && _controller is not null;
    internal Task InitialModeApplied => _initialModeApplied?.Task ?? Task.CompletedTask;

    internal void InvalidateBrowserController()
    {
        SetBrowserController(null);
        _browserVisual = null;
        _angleCapture?.Stop();
        _capture?.Stop();
        Update();
    }

    internal void ReportBrowserRecoveryFailure(string message)
    {
        if (_disposed)
            return;

        _failure = $"Windows browser recovery failed: {message}";
        _owner.ReportCompositionStatus(_failure);
    }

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
        catch (Exception ex) when (_backend.IsBrowserRecovering && WindowsNativeWebViewBackend.IsClosedRuntimeException(ex))
        {
            // The recovery update will bind the replacement controller.
        }
        catch (Exception ex)
        {
            Fail(ex.Message);
            if (!_disposed)
            {
                try
                {
                    await StopAsync(useEmbeddedController: true);
                }
                catch (Exception fallbackError)
                {
                    Fail($"{ex.Message} Embedded fallback: {fallbackError.Message}");
                }
            }
        }
        finally
        {
            _initialModeApplied?.TrySetResult();
            _updateRunning = false;
            if (_disposed)
                await DisposeResourcesAsync();
            else if (_updatePending)
                Update();
        }
    }

    private async Task ApplyUpdateAsync()
    {
        if (_backend.IsBrowserRecovering)
        {
            ResetResize();
            await ReleaseCaptureAsync(keepRendererResources: false);
            return;
        }

        if (_interop is null || _interop.IsLost)
        {
            _interop = null;
            _angleZeroCopyUnavailable = false;
            await ReleaseCaptureAsync(keepRendererResources: false);
            if (!_disposed)
                await ProbeAsync();
        }
        if (_disposed || _backend.IsBrowserRecovering)
            return;

        if (_owner.RenderMode != NativeWebViewRenderMode.Composited)
        {
            await StopAsync(useEmbeddedController: true);
            _owner.ReportCompositionStatus(_failure);
            return;
        }

        if (!IsSupported)
            throw new NotSupportedException("This window cannot import D3D11 capture textures into Avalonia.");

        var (size, scale) = GetRequestedViewport();
        if (_controller is null)
        {
            await ReleaseCaptureAsync(keepRendererResources: false);
            if (_disposed || _backend.IsBrowserRecovering)
                return;

            _failure = null;
            _owner.ReportCompositionStatus("Starting Windows composition…");
            var (visual, controller) = await _backend.StartCompositionAsync(this,
                new System.Drawing.Size(size.Width, size.Height), scale, _lifetime.Token);
            _lifetime.Token.ThrowIfCancellationRequested();
            if (!_backend.IsCurrentCompositionController(this, controller))
                return;

            _browserVisual = visual;
            _browserSize = size;
            _browserScale = scale;
            SetBrowserController(controller);
            _owner.ReportCompositionStatus(null);
        }

        if (!CanPresent())
        {
            RestoreHostCursor();
            ResetResize();
            _backend.SetCompositionVisibility(this, false);
            await ReleaseCaptureAsync(keepRendererResources: false, keepIdleDevice: CanPresentViewport());
            return;
        }

        (size, scale) = GetRequestedViewport();
        var needsResize = size != _browserSize || scale != _browserScale;
        var logicalSize = new Vector(_owner.Bounds.Width, _owner.Bounds.Height);
        if (_surfaceVisual is not null)
            _surfaceVisual.Size = logicalSize;
        if (_angleCapture is not null)
        {
            if (_angleZeroCopyUnavailable)
            {
                await ReleaseCaptureAsync(keepRendererResources: false);
                if (!CanPresent() || _backend.IsBrowserRecovering)
                    return;
                (size, scale) = GetRequestedViewport();
            }
            else
            {
                _angleCapture.SetVisualSize(logicalSize);
                _angleCapture.SetFrameRateLimit(_owner.CompositedFrameRateLimit);
                if (!needsResize)
                {
                    ResetResize();
                    return;
                }
                if (WaitForResize(size, scale))
                    return;

                ResetResize();
                var pixelSizeChanged = size != _browserSize;
                if (pixelSizeChanged || scale != _browserScale)
                {
                    _backend.ResizeComposition(this, new System.Drawing.Size(size.Width, size.Height), scale);
                    _browserSize = size;
                    _browserScale = scale;
                }
                if (!pixelSizeChanged || await _angleCapture.ResizeAsync(size, _lifetime.Token))
                    return;

                await ReleaseCaptureAsync(keepRendererResources: false);
                if (!CanPresent() || _backend.IsBrowserRecovering)
                    return;
                (size, scale) = GetRequestedViewport();
            }
        }
        else if (_capture is not null)
        {
            _capture.SetFrameRateLimit(_owner.CompositedFrameRateLimit);
            if (!needsResize)
            {
                ResetResize();
                return;
            }
            if (WaitForResize(size, scale))
                return;

            // Keep the capture session, device, and last presented surface while replacing size-dependent buffers in place.
            ResetResize();
            var pixelSizeChanged = size != _browserSize;
            if (pixelSizeChanged || scale != _browserScale)
            {
                _backend.ResizeComposition(this, new System.Drawing.Size(size.Width, size.Height), scale);
                _browserSize = size;
                _browserScale = scale;
            }
            if (!pixelSizeChanged || await _capture.ResizeAsync(size, _interop!, _lifetime.Token))
                return;

            await ReleaseCaptureAsync(keepRendererResources: true);
            if (!CanPresent() || _backend.IsBrowserRecovering)
                return;
            (size, scale) = GetRequestedViewport();
        }

        ResetResize();
        if (size != _browserSize || scale != _browserScale)
        {
            _backend.ResizeComposition(this, new System.Drawing.Size(size.Width, size.Height), scale);
            _browserSize = size;
            _browserScale = scale;
        }
        await StartCaptureAsync(size);
    }

    private (PixelSize Size, double Scale) GetRequestedViewport()
    {
        var scale = _topLevel.RenderScaling;
        var size = PixelSize.FromSize(_owner.Bounds.Size, scale);
        return (new PixelSize(Math.Max(1, size.Width), Math.Max(1, size.Height)), scale);
    }

    private bool CanPresent() => CanPresentViewport() && HasVisibleOpacity();

    private bool CanPresentViewport() =>
        !_disposed && _controller is not null && _owner.RenderMode == NativeWebViewRenderMode.Composited &&
        _owner.IsEffectivelyVisible && _topLevel is not Window { WindowState: WindowState.Minimized } &&
        _owner.Bounds.Width > 0 && _owner.Bounds.Height > 0 && HasVisibleViewport();

    private bool HasVisibleOpacity()
    {
        foreach (var visual in _visibilityAncestors)
        {
            if (visual.Opacity <= 0)
                return false;
        }

        return true;
    }

    private bool HasVisibleViewport() =>
        _effectiveViewport is not { } viewport ||
        (viewport.Width > 0 && viewport.Height > 0 && viewport.Intersects(new Rect(_owner.Bounds.Size)));

    private bool WaitForResize(PixelSize size, double scale)
    {
        if (_pendingResize == (size, scale))
            return _resizeTimer!.IsEnabled;

        _pendingResize = (size, scale);
        if (_resizeTimer is null)
        {
            _resizeTimer = new DispatcherTimer { Interval = ResizeDelay };
            _resizeTimer.Tick += OnResizeSettled;
        }
        _resizeTimer.Stop();
        _resizeTimer.Start();
        return true;
    }

    private void OnResizeSettled(object? sender, EventArgs args)
    {
        _resizeTimer!.Stop();
        Update();
    }

    private void ResetResize()
    {
        _pendingResize = null;
        _resizeTimer?.Stop();
    }

    private async Task ProbeAsync()
    {
        if (!_backend.Features.Supports(NativeWebViewFeature.CompositedRendering) ||
            ElementComposition.GetElementVisual(_owner) is not { } visual)
            return;

        try
        {
            if (!GraphicsCaptureSession.IsSupported())
                return;
        }
        catch (UnauthorizedAccessException)
        {
            return;
        }

        var interop = await visual.Compositor.TryGetCompositionGpuInterop().AsTask().WaitAsync(_lifetime.Token);
        if (interop?.DeviceLuid is { Length: sizeof(long) } &&
            D3D11CaptureDevice.TryGetSupportedHandleType(interop) is not null)
            _interop = interop;
    }

    private async Task StartCaptureAsync(PixelSize size)
    {
        StopIdleDeviceRelease();

        // Prefer the zero-copy ANGLE/Skia fast path when Avalonia renders via ANGLE D3D11 + Skia OpenGL.
        if (!_angleZeroCopyUnavailable && _surface is null && ElementComposition.GetElementVisual(_owner) is { } elementVisual)
        {
            var angleCapture = await WindowsAngleCompositedCapture.TryCreateAndStartAsync(
                elementVisual.Compositor,
                _owner,
                size,
                _browserVisual!,
                _owner.RenderStatisticsTracker,
                OnAngleCaptureFailure,
                _lifetime.Token,
                _owner.CompositedFrameRateLimit);
            if (angleCapture is not null)
            {
                _angleCapture = angleCapture;
                if (_controller is not null)
                    _backend.SetCompositionVisibility(this, CanPresent());
                return;
            }
            _angleZeroCopyUnavailable = true;
            if (_disposed || _backend.IsBrowserRecovering || !CanPresent())
                return;
        }

        if (_surface is null)
        {
            var compositor = ElementComposition.GetElementVisual(_owner)!.Compositor;
            _surface = compositor.CreateDrawingSurface();
            _surfaceVisual = compositor.CreateSurfaceVisual();
            _surfaceVisual.Surface = _surface;
            _surfaceVisual.Size = new Vector(_owner.Bounds.Width, _owner.Bounds.Height);
            ElementComposition.SetElementChildVisual(_owner, _surfaceVisual);
        }

        var interop = _interop!;
        _device ??= new D3D11CaptureDevice(interop.DeviceLuid!);
        _capture = new WindowsCompositedCapture(size, _surface, _device, _owner.RenderStatisticsTracker, Fail);
        _capture.SetFrameRateLimit(_owner.CompositedFrameRateLimit);
        await _capture.StartAsync(_browserVisual!, interop, _lifetime.Token);
        if (_controller is not null)
            _backend.SetCompositionVisibility(this, CanPresent());
    }

    private void OnAngleCaptureFailure(string message)
    {
        if (_disposed)
            return;

        if (!_angleZeroCopyUnavailable && _interop is { IsLost: false })
        {
            _angleZeroCopyUnavailable = true;
            _angleCapture?.Stop();
            Update();
            return;
        }

        Fail(message);
    }

    private void Fail(string message)
    {
        if (_disposed)
            return;
        _failure = $"Windows composition failed: {message}";
        _owner.SetCurrentValue(WebView.RenderModeProperty, NativeWebViewRenderMode.Embedded);
        _owner.ReportCompositionStatus(_failure);
    }

    private async Task StopAsync(bool useEmbeddedController)
    {
        ResetResize();
        SetBrowserController(null);
        _browserVisual = null;
        try
        {
            await ReleaseCaptureAsync(keepRendererResources: false);
        }
        finally
        {
            if (useEmbeddedController)
                await _backend.UseEmbeddedControllerAsync(this, _lifetime.Token);
        }
    }

    private async Task ReleaseCaptureAsync(bool keepRendererResources, bool keepIdleDevice = false)
    {
        var angleCapture = _angleCapture;
        _angleCapture = null;
        var capture = _capture;
        _capture = null;
        try
        {
            if (angleCapture is not null)
            {
                try
                {
                    var expectRender = !_disposed && _owner.IsEffectivelyVisible && HasVisibleOpacity() &&
                        _topLevel is not Window { WindowState: WindowState.Minimized };
                    await angleCapture.DisposeAsync(expectRender);
                }
                finally
                {
                    if (ElementComposition.GetElementChildVisual(_owner) == angleCapture.Visual)
                        ElementComposition.SetElementChildVisual(_owner, null);
                }
            }
            if (capture is not null)
                await capture.DisposeAsync();
        }
        finally
        {
            if (!keepRendererResources)
            {
                try
                {
                    using var surface = _surface;
                    var surfaceVisual = _surfaceVisual;
                    _surface = null;
                    _surfaceVisual = null;
                    if (surfaceVisual is not null && ElementComposition.GetElementChildVisual(_owner) == surfaceVisual)
                        ElementComposition.SetElementChildVisual(_owner, null);
                }
                finally
                {
                    if (keepIdleDevice && _device is not null)
                        _idleDeviceRelease ??= DispatcherTimer.RunOnce(ReleaseDevice, OpacityDeviceRetention);
                    else
                        ReleaseDevice();
                }
            }
        }
    }

    private void StopIdleDeviceRelease()
    {
        _idleDeviceRelease?.Dispose();
        _idleDeviceRelease = null;
    }

    private void ReleaseDevice()
    {
        StopIdleDeviceRelease();
        var device = _device;
        _device = null;
        device?.Dispose();
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        SetBrowserController(null);
        _lifetime.Cancel();
        _backend.ReleaseCompositedPresenter(this);
        ResetResize();
        if (_resizeTimer is not null)
            _resizeTimer.Tick -= OnResizeSettled;
        _topLevel.ScalingChanged -= OnScalingChanged;
        if (_topLevel is WindowBase window)
            window.PositionChanged -= OnWindowPositionChanged;
        foreach (var visual in _visibilityAncestors)
            visual.PropertyChanged -= OnVisibilityChanged;
        _visibilityAncestors.Clear();
        _owner.EffectiveViewportChanged -= OnEffectiveViewportChanged;
        _owner.LayoutUpdated -= OnLayoutUpdated;
        _owner.PointerPressed -= OnPointerPressed;
        _owner.PointerReleased -= OnPointerReleased;
        _owner.PointerMoved -= OnPointerMoved;
        _owner.PointerExited -= OnPointerExited;
        _owner.PointerWheelChanged -= OnPointerWheelChanged;
        if (!_updateRunning)
        {
            _initialModeApplied?.TrySetResult();
            _ = DisposeResourcesAsync();
        }
    }

    private async Task DisposeResourcesAsync()
    {
        try
        {
            await StopAsync(useEmbeddedController: false);
        }
        catch (Exception)
        {
            // The window can close while the compositor or WebView2 is shutting down.
        }
        finally
        {
            _lifetime.Dispose();
        }
    }

    private void OnScalingChanged(object? sender, EventArgs args) => Update();

    private void OnVisibilityChanged(object? sender, AvaloniaPropertyChangedEventArgs args)
    {
        if (args.Property == Visual.IsVisibleProperty || args.Property == Window.WindowStateProperty)
            Update();
        else if (args.Property == Visual.OpacityProperty && _owner.RenderMode == NativeWebViewRenderMode.Composited &&
                 (args.GetOldValue<double>() <= 0) != (args.GetNewValue<double>() <= 0))
            Update();
    }

    private void OnEffectiveViewportChanged(object? sender, EffectiveViewportChangedEventArgs args)
    {
        var wasVisible = HasVisibleViewport();
        _effectiveViewport = args.EffectiveViewport;
        if (_owner.RenderMode == NativeWebViewRenderMode.Composited && wasVisible != HasVisibleViewport())
            Update();
    }

    private void OnWindowPositionChanged(object? sender, PixelPointEventArgs args) => UpdatePopupPosition();

    private void OnLayoutUpdated(object? sender, EventArgs args)
    {
        if (_controller is null || _positionUpdatePending)
            return;

        _positionUpdatePending = true;
        // Avalonia moves the native holder at AfterRender after layout changes.
        Dispatcher.UIThread.Post(_updatePopupPositionAction, DispatcherPriority.Background);
    }

    private void OnDeferredPopupPositionUpdate()
    {
        _positionUpdatePending = false;
        UpdatePopupPosition();
    }

    private void UpdatePopupPosition()
    {
        if (!_disposed && _controller is not null)
            _backend.UpdateCompositionPosition(this);
    }

    private void SetBrowserController(CoreWebView2CompositionController? controller)
    {
        var previous = _controller;
        _controller = controller;
        if (previous is not null)
        {
            RemoveCursorSubclass();
            try
            {
                previous.CursorChanged -= OnBrowserCursorChanged;
            }
            catch (Exception ex) when (ex is COMException || WindowsNativeWebViewBackend.IsClosedRuntimeException(ex))
            {
                // The browser can disconnect before the presenter is notified of its exit.
            }
            RestoreHostCursor();
        }
        if (controller is not null)
        {
            controller.CursorChanged += OnBrowserCursorChanged;
            if (_topLevel.TryGetPlatformHandle() is { HandleDescriptor: "HWND", Handle: var window } && window != 0 &&
                SetWindowSubclass(window, _cursorSubclass, 0, 0))
                _cursorWindow = window;
        }
    }

    private void RemoveCursorSubclass()
    {
        if (_cursorWindow == 0)
            return;

        RemoveWindowSubclass(_cursorWindow, _cursorSubclass, 0);
        _cursorWindow = 0;
    }

    private void OnBrowserCursorChanged(object? sender, object args)
    {
        if (!ReferenceEquals(sender, _controller))
            return;

        if (TryGetCursorOverWindow(_cursorWindow, out var position) && TryApplyBrowserCursor(position))
            _browserCursorApplied = true;
        else
            RestoreHostCursor();
    }

    private nint OnCursorWindowMessage(nint window, uint message, nint wParam, nint lParam, nuint subclassId, nuint referenceData)
    {
        if (message == WmSetCursor && wParam == window && (lParam & 0xffff) == HtClient && (lParam >> 16) != 0)
        {
            _browserCursorApplied = GetCursorPos(out var position) && TryApplyBrowserCursor(position);
            if (_browserCursorApplied)
                return 1;
        }
        else if (message == WmNcDestroy)
        {
            RemoveCursorSubclass();
        }

        return DefSubclassProc(window, message, wParam, lParam);
    }

    private bool TryApplyBrowserCursor(System.Drawing.Point position)
    {
        if (_controller is not { } controller || !CanPresent() ||
            _topLevel.InputHitTest(_topLevel.PointToClient(new PixelPoint(position.X, position.Y))) != _owner)
            return false;

        try
        {
            // WebView2 owns this handle. An unavailable cursor leaves the host cursor in place.
            var cursor = controller.Cursor;
            if (cursor == 0)
                return false;

            SetCursor(cursor);
            return true;
        }
        catch (Exception ex) when (ex is COMException || WindowsNativeWebViewBackend.IsClosedRuntimeException(ex))
        {
            return false;
        }
    }

    private void RestoreHostCursor()
    {
        if (!_browserCursorApplied)
            return;

        _browserCursorApplied = false;
        if (_topLevel.TryGetPlatformHandle() is { Handle: var window } &&
            TryGetCursorOverWindow(window, out var position) &&
            new Rect(_topLevel.ClientSize).Contains(_topLevel.PointToClient(new PixelPoint(position.X, position.Y))))
            SendMessageW(window, WmSetCursor, window, (WmMouseMove << 16) | HtClient);
    }

    private static bool TryGetCursorOverWindow(nint window, out System.Drawing.Point position) =>
        GetCursorPos(out position) && window != 0 && WindowFromPoint(position) == window;

    private void OnPointerPressed(object? sender, PointerPressedEventArgs args)
    {
        if (_controller is not { } controller)
            return;
        var kind = args.GetCurrentPoint(_owner).Properties.PointerUpdateKind switch
        {
            PointerUpdateKind.LeftButtonPressed => args.ClickCount == 2
                ? CoreWebView2MouseEventKind.LeftButtonDoubleClick : CoreWebView2MouseEventKind.LeftButtonDown,
            PointerUpdateKind.RightButtonPressed => CoreWebView2MouseEventKind.RightButtonDown,
            PointerUpdateKind.MiddleButtonPressed => CoreWebView2MouseEventKind.MiddleButtonDown,
            _ => CoreWebView2MouseEventKind.Move,
        };
        controller.MoveFocus(CoreWebView2MoveFocusReason.Programmatic);
        args.Pointer.Capture(_owner);
        SendMouse(args, kind);
    }

    private void OnPointerReleased(object? sender, PointerReleasedEventArgs args)
    {
        if (_controller is null)
            return;
        var kind = args.InitialPressMouseButton switch
        {
            MouseButton.Left => CoreWebView2MouseEventKind.LeftButtonUp,
            MouseButton.Right => CoreWebView2MouseEventKind.RightButtonUp,
            MouseButton.Middle => CoreWebView2MouseEventKind.MiddleButtonUp,
            _ => CoreWebView2MouseEventKind.Move,
        };
        SendMouse(args, kind);
        args.Pointer.Capture(null);
    }

    private void OnPointerMoved(object? sender, PointerEventArgs args) => SendMouse(args, CoreWebView2MouseEventKind.Move);

    private void OnPointerExited(object? sender, PointerEventArgs args)
    {
        _controller?.SendMouseInput(CoreWebView2MouseEventKind.Leave, CoreWebView2MouseEventVirtualKeys.None, 0, default);
        RestoreHostCursor();
    }

    private void OnPointerWheelChanged(object? sender, PointerWheelEventArgs args)
    {
        if (args.Delta.Y != 0)
            SendMouse(args, CoreWebView2MouseEventKind.Wheel, unchecked((uint)(int)Math.Round(args.Delta.Y * 120)));
        if (args.Delta.X != 0)
            SendMouse(args, CoreWebView2MouseEventKind.HorizontalWheel, unchecked((uint)(int)Math.Round(args.Delta.X * 120)));
    }

    private void SendMouse(PointerEventArgs args, CoreWebView2MouseEventKind kind, uint data = 0)
    {
        if (_controller is not { } controller)
            return;
        var point = args.GetCurrentPoint(_owner);
        var keys = CoreWebView2MouseEventVirtualKeys.None;
        if (point.Properties.IsLeftButtonPressed) keys |= CoreWebView2MouseEventVirtualKeys.LeftButton;
        if (point.Properties.IsMiddleButtonPressed) keys |= CoreWebView2MouseEventVirtualKeys.MiddleButton;
        if (point.Properties.IsRightButtonPressed) keys |= CoreWebView2MouseEventVirtualKeys.RightButton;
        if (args.KeyModifiers.HasFlag(KeyModifiers.Control)) keys |= CoreWebView2MouseEventVirtualKeys.Control;
        if (args.KeyModifiers.HasFlag(KeyModifiers.Shift)) keys |= CoreWebView2MouseEventVirtualKeys.Shift;
        var bounds = _owner.Bounds;
        controller.SendMouseInput(kind, keys, data,
            new System.Drawing.Point(
                (int)(point.Position.X / Math.Max(1, bounds.Width) * _browserSize.Width),
                (int)(point.Position.Y / Math.Max(1, bounds.Height) * _browserSize.Height)));
        args.Handled = true;
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out System.Drawing.Point point);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint WindowFromPoint(System.Drawing.Point point);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint SetCursor(nint cursor);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint SendMessageW(nint window, uint message, nint wParam, nint lParam);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate nint WindowSubclassProc(nint window, uint message, nint wParam, nint lParam, nuint subclassId, nuint referenceData);

    [DllImport("comctl32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowSubclass(nint window, WindowSubclassProc callback, nuint subclassId, nuint referenceData);

    [DllImport("comctl32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RemoveWindowSubclass(nint window, WindowSubclassProc callback, nuint subclassId);

    [DllImport("comctl32.dll", ExactSpelling = true)]
    private static extern nint DefSubclassProc(nint window, uint message, nint wParam, nint lParam);
}
#endif
