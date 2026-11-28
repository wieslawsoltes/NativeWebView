#if WINDOWS
using System.ComponentModel;
using System.Drawing;
using System.Numerics;
using System.Runtime.InteropServices;
using Microsoft.Web.WebView2.Core;
using NativeWebView.Controls;
using Windows.System;
using WinRT;
using WindowsCompositor = Windows.UI.Composition.Compositor;
using WindowsVisual = Windows.UI.Composition.ContainerVisual;

namespace NativeWebView.Platform.Windows;

public sealed partial class WindowsNativeWebViewBackend : INativeWebViewCompositedBackend
{
    private WindowsCompositedPresenter? _compositedPresenter;
    private BrowserCompositionVisual? _compositionVisual;
    private Point? _compositionScreenOrigin;

    INativeWebViewCompositedPresenter INativeWebViewCompositedBackend.CreateCompositedPresenter(
        global::NativeWebView.Controls.NativeWebView owner)
    {
        _compositedPresenter?.Dispose();
        return _compositedPresenter = new WindowsCompositedPresenter(this, owner);
    }

    internal async Task<(WindowsVisual Visual, CoreWebView2CompositionController Controller)> StartCompositionAsync(
        WindowsCompositedPresenter presenter, Size size, double scale, CancellationToken cancellationToken)
    {
        await WaitForRuntimeMutationAsync(cancellationToken);
        try
        {
            EnsureNotDisposed();
            if (!ReferenceEquals(_compositedPresenter, presenter) || _childWindowHandle == 0 || _parentWindowHandle == 0)
                throw new InvalidOperationException("The Windows browser is detached.");

            _compositionVisual ??= new BrowserCompositionVisual();
            if (_controller is not CoreWebView2CompositionController)
            {
                SyncNavigationSnapshotFromRuntime();
                DestroyRuntimeController();
                EnsureNotDisposed();
            }

            // Keep the controller parent and root visual for the lifetime of the browser.
            // The child HWND tracks the viewport for WebView2 popups when its holder has an empty region.
            var source = _compositionVisual;
            if (!IsRuntimeReady())
            {
                source.Visual.Size = new Vector2(size.Width, size.Height);
                _compositionAttachment = new CompositionAttachment(_childWindowHandle, source.RootVisual, size, scale, InitiallyVisible: false);
                await InitializeAttachedRuntimeAsync(CancellationToken.None, reportInitializationFailure: false);
            }

            var controller = (CoreWebView2CompositionController)_controller!;
            if (ReferenceEquals(_compositedPresenter, presenter) && _parentWindowHandle != 0)
            {
                HideNativeHolder();
                ResizeComposition(presenter, size, scale);
                _compositionScreenOrigin = null;
                UpdateCompositionPosition(presenter);
            }

            return (source.Visual, controller);
        }
        finally
        {
            _runtimeGate.Release();
        }
    }

    internal async Task UseEmbeddedControllerAsync(WindowsCompositedPresenter presenter, CancellationToken cancellationToken)
    {
        if (_compositionVisual is null)
            return;

        await WaitForRuntimeMutationAsync(cancellationToken);
        try
        {
            if (_disposed || !ReferenceEquals(_compositedPresenter, presenter) || _compositionVisual is null)
                return;

            SyncNavigationSnapshotFromRuntime();
            try
            {
                DestroyRuntimeController();
            }
            finally
            {
                try
                {
                    ClearCompositionAttachment();
                }
                finally
                {
                    ShowNativeHolder();
                }
            }

            if (!_disposed && _parentWindowHandle != 0)
                await InitializeAttachedRuntimeAsync(CancellationToken.None);
        }
        finally
        {
            _runtimeGate.Release();
        }
    }

    internal bool IsCurrentCompositionController(WindowsCompositedPresenter presenter, CoreWebView2CompositionController controller) =>
        ReferenceEquals(_compositedPresenter, presenter) && ReferenceEquals(_controller, controller) && IsRuntimeReady();

    internal void ReleaseCompositedPresenter(WindowsCompositedPresenter presenter)
    {
        if (!ReferenceEquals(_compositedPresenter, presenter))
            return;

        try
        {
            SetCompositionVisibility(presenter, false);
        }
        catch (Exception)
        {
            // The native controller can be closing as Avalonia detaches the presenter.
        }
        finally
        {
            _compositedPresenter = null;
        }
    }

    internal void SetCompositionVisibility(WindowsCompositedPresenter presenter, bool isVisible)
    {
        if (ReferenceEquals(_compositedPresenter, presenter) && _controller is CoreWebView2CompositionController controller &&
            controller.IsVisible != isVisible)
        {
            controller.IsVisible = isVisible;
            if (isVisible)
                NotifyTabFocusReady();
        }
    }

    internal void ResizeComposition(WindowsCompositedPresenter presenter, Size size, double scale)
    {
        if (!ReferenceEquals(_compositedPresenter, presenter) || _compositionAttachment is not { } attachment ||
            _controller is not CoreWebView2CompositionController controller)
            return;

        var sizeChanged = size != attachment.PixelSize;
        var scaleChanged = scale != attachment.RasterizationScale;
        if (!sizeChanged && !scaleChanged)
            return;

        _compositionAttachment = attachment with { PixelSize = size, RasterizationScale = scale };
        if (scaleChanged)
            controller.RasterizationScale = scale;
        if (sizeChanged)
        {
            _compositionVisual!.Visual.Size = new Vector2(size.Width, size.Height);
            UpdateControllerBounds();
        }
    }

    internal void UpdateCompositionPosition(WindowsCompositedPresenter presenter)
    {
        if (!ReferenceEquals(_compositedPresenter, presenter) || _compositionAttachment is not { } attachment ||
            _controller is not CoreWebView2CompositionController controller)
            return;

        var screenOrigin = Point.Empty;
        if (ClientToScreen(attachment.ParentWindow, ref screenOrigin) && screenOrigin != _compositionScreenOrigin)
        {
            controller.NotifyParentWindowPositionChanged();
            _compositionScreenOrigin = screenOrigin;
        }
    }

    private void DisposeCompositionVisual()
    {
        var source = _compositionVisual;
        _compositionVisual = null;
        _compositionScreenOrigin = null;
        source?.Dispose();
    }

    // An invisible region disables the holder's drawing and mouse hit testing while
    // Avalonia keeps repositioning it for the embedded mode.
    private void HideNativeHolder()
    {
        var region = CreateRectRgn(0, 0, 0, 0);
        if (region == 0)
            throw new Win32Exception();
        if (SetWindowRgn(_parentWindowHandle, region, true) == 0)
        {
            var error = Marshal.GetLastWin32Error();
            DeleteObject(region);
            throw new Win32Exception(error);
        }
    }

    private void ShowNativeHolder()
    {
        if (_parentWindowHandle != 0)
            SetWindowRgn(_parentWindowHandle, 0, true);
    }

    private sealed class BrowserCompositionVisual : IDisposable
    {
        [ThreadStatic]
        private static DispatcherQueueController? s_dispatcherQueueController;
        private readonly WindowsCompositor _compositor;

        public BrowserCompositionVisual()
        {
            EnsureDispatcherQueue();
            _compositor = new WindowsCompositor();
            try
            {
                Visual = _compositor.CreateContainerVisual();
                try
                {
                    RootVisual = Marshal.GetObjectForIUnknown(((IWinRTObject)Visual).NativeObject.ThisPtr);
                }
                catch
                {
                    Visual.Dispose();
                    throw;
                }
            }
            catch
            {
                _compositor.Dispose();
                throw;
            }
        }

        public WindowsVisual Visual { get; }
        public object RootVisual { get; }

        public void Dispose()
        {
            try
            {
                Visual.Dispose();
            }
            finally
            {
                _compositor.Dispose();
            }
        }

        private static void EnsureDispatcherQueue()
        {
            if (DispatcherQueue.GetForCurrentThread() is not null)
                return;

            // Consecutive browser instances on the UI thread share the Windows queue.
            var options = new DispatcherQueueOptions(12, 2, 0);
            D3D11CaptureDevice.Check(CreateDispatcherQueueController(options, out var abi), "Create Windows dispatcher queue");
            try
            {
                s_dispatcherQueueController = MarshalInspectable<DispatcherQueueController>.FromAbi(abi);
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

    [DllImport("gdi32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern nint CreateRectRgn(int left, int top, int right, int bottom);

    [DllImport("gdi32.dll", ExactSpelling = true)]
    private static extern int DeleteObject(nint handle);

    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern int SetWindowRgn(nint window, nint region, [MarshalAs(UnmanagedType.Bool)] bool redraw);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ClientToScreen(nint window, ref Point point);
}
#endif
