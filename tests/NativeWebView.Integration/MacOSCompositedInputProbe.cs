using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.VisualTree;
using NativeWebView.Core;
using WebViewControl = NativeWebView.Controls.NativeWebView;

namespace NativeWebView.Integration;

internal static class MacOSCompositedInputProbe
{
    private const string ObjectiveC = "/usr/lib/libobjc.A.dylib";

    public static async Task RunAsync(WebViewControl webView, CancellationToken cancellationToken)
    {
        if (TopLevel.GetTopLevel(webView) is not { } topLevel ||
            topLevel.TryGetPlatformHandle() is not IMacOSTopLevelPlatformHandle { NSView: not 0, NSWindow: not 0 } owner ||
            !webView.TryGetViewHandle(out var browser) || browser.Handle == 0 ||
            webView.GetVisualParent() is not Control parent)
        {
            throw new InvalidOperationException("The macOS input probe requires an attached WKWebView and AppKit window.");
        }

        var originalMode = webView.RenderMode;
        var originalRateLimit = webView.CompositedFrameRateLimit;
        var originalEnabled = parent.IsEnabled;
        var originalMargin = parent.Margin;
        var originalEffect = parent.Effect;
        try
        {
            var attachment = Send(browser.Handle, Selector("superview"));
            webView.RenderMode = NativeWebViewRenderMode.Composited;
            var hasHardwareUnderlay = false;
            for (var attempt = 0; attempt < 25; attempt++)
            {
                await Task.Delay(50, cancellationToken).ConfigureAwait(true);
                if (Send(browser.Handle, Selector("superview")) != attachment)
                {
                    hasHardwareUnderlay = true;
                    break;
                }

                if (webView.FrameTransport == NativeWebViewFrameTransport.CpuBitmap)
                    break;
            }
            if (hasHardwareUnderlay && (Send(owner.NSWindow, Selector("occlusionState")).ToInt64() & 2) != 0)
            {
                await WaitForAsync(() => IsDescendantOf(HitTestCenter(webView, topLevel, owner), browser.Handle),
                    "The enabled hardware underlay did not receive AppKit hit tests.", cancellationToken);

                // Verify real mouse click, firstResponder focus, keyboard typing, hover, and cursor updates
                // through NSApplication's event monitor and runloop while WKWebView is in the hardware underlay.
                if (SendBool(owner.NSWindow, Selector("isKeyWindow")) != 0)
                {
                    await webView.ExecuteScriptAsync(
                        """
                        (() => {
                            const input = document.createElement('input');
                            input.id = '__nwv_probe_input';
                            input.style.cssText = 'position:fixed;inset:0;width:100%;height:100%;z-index:2147483647;opacity:0.01';
                            window.__nwvProbeClicks = 0;
                            input.addEventListener('click', () => { window.__nwvProbeClicks++; });
                            document.body.appendChild(input);
                        })();
                        """,
                        cancellationToken).ConfigureAwait(true);
                    try
                    {
                        await Task.Delay(100, cancellationToken).ConfigureAwait(true);
                        _ = SendBool(owner.NSWindow, Selector("makeFirstResponder:"), owner.NSView);
                        var winPt = GetCenterInWindow(webView, topLevel, owner);
                        var winNum = SendNInt(owner.NSWindow, Selector("windowNumber"));
                        var nsEventCls = GetClass("NSEvent");
                        var nsApp = Send(GetClass("NSApplication"), Selector("sharedApplication"));
                        var downEv = CreateMouseEvent(
                            nsEventCls,
                            Selector("mouseEventWithType:location:modifierFlags:timestamp:windowNumber:context:eventNumber:clickCount:pressure:"),
                            1,
                            winPt,
                            0,
                            0,
                            winNum,
                            IntPtr.Zero,
                            1,
                            1,
                            1.0f);
                        var upEv = CreateMouseEvent(
                            nsEventCls,
                            Selector("mouseEventWithType:location:modifierFlags:timestamp:windowNumber:context:eventNumber:clickCount:pressure:"),
                            2,
                            winPt,
                            0,
                            0,
                            winNum,
                            IntPtr.Zero,
                            1,
                            1,
                            0.0f);
                        PostEvent(nsApp, Selector("postEvent:atStart:"), downEv, 0);
                        PostEvent(nsApp, Selector("postEvent:atStart:"), upEv, 0);

                        await WaitForAsync(
                            () => IsDescendantOf(Send(owner.NSWindow, Selector("firstResponder")), browser.Handle),
                            "Clicking the enabled hardware underlay did not transfer native firstResponder focus to WKWebView.",
                            cancellationToken).ConfigureAwait(true);

                        await WaitForAsync(
                            async () => await webView.ExecuteScriptAsync(
                                "window.__nwvProbeClicks === 1 && document.activeElement && document.activeElement.id === '__nwv_probe_input'",
                                cancellationToken).ConfigureAwait(true) == "true",
                            "Clicking the enabled hardware underlay did not fire DOM click or focus the textbox.",
                            cancellationToken).ConfigureAwait(true);

                        var chars = CreateNSString("a");
                        try
                        {
                            var keyDown = CreateKeyEvent(
                                nsEventCls,
                                Selector("keyEventWithType:location:modifierFlags:timestamp:windowNumber:context:characters:charactersIgnoringModifiers:isARepeat:keyCode:"),
                                10,
                                winPt,
                                0,
                                0,
                                winNum,
                                IntPtr.Zero,
                                chars,
                                chars,
                                0,
                                0);
                            PostEvent(nsApp, Selector("postEvent:atStart:"), keyDown, 0);
                        }
                        finally
                        {
                            if (chars != IntPtr.Zero)
                                SendVoid(chars, Selector("release"));
                        }

                        await WaitForAsync(
                            async () => await webView.ExecuteScriptAsync(
                                "document.getElementById('__nwv_probe_input')?.value === 'a'",
                                cancellationToken).ConfigureAwait(true) == "true",
                            "Typing into a focused textbox inside the hardware underlay did not insert text.",
                            cancellationToken).ConfigureAwait(true);

                        // Verify hover (:hover, DOM mousemove) and native NSCursor updates over a link, then exit.
                        await webView.ExecuteScriptAsync(
                            """
                            (() => {
                                document.getElementById('__nwv_probe_input')?.remove();
                                const link = document.createElement('a');
                                link.id = '__nwv_probe_link';
                                link.href = 'https://example.com/';
                                link.textContent = 'Hover Link';
                                link.style.cssText = 'position:fixed;inset:0;width:100%;height:100%;z-index:2147483647;display:block;cursor:pointer;background:rgba(0,0,0,0.01)';
                                window.__nwvProbeMoves = 0;
                                link.addEventListener('mousemove', () => { window.__nwvProbeMoves++; });
                                document.body.appendChild(link);
                            })();
                            """,
                            cancellationToken).ConfigureAwait(true);
                        await Task.Delay(100, cancellationToken).ConfigureAwait(true);

                        var cursorCls = GetClass("NSCursor");
                        var handCursor = Send(cursorCls, Selector("pointingHandCursor"));
                        var move1 = CreateMouseEvent(
                            nsEventCls,
                            Selector("mouseEventWithType:location:modifierFlags:timestamp:windowNumber:context:eventNumber:clickCount:pressure:"),
                            5,
                            new NativePoint(winPt.X - 8, winPt.Y),
                            0,
                            0,
                            winNum,
                            IntPtr.Zero,
                            2,
                            0,
                            0.0f);
                        var move2 = CreateMouseEvent(
                            nsEventCls,
                            Selector("mouseEventWithType:location:modifierFlags:timestamp:windowNumber:context:eventNumber:clickCount:pressure:"),
                            5,
                            winPt,
                            0,
                            0,
                            winNum,
                            IntPtr.Zero,
                            3,
                            0,
                            0.0f);
                        PostEvent(nsApp, Selector("postEvent:atStart:"), move1, 0);
                        PostEvent(nsApp, Selector("postEvent:atStart:"), move2, 0);

                        await WaitForAsync(
                            async () => await webView.ExecuteScriptAsync(
                                "window.__nwvProbeMoves >= 1 && document.getElementById('__nwv_probe_link')?.matches(':hover') === true",
                                cancellationToken).ConfigureAwait(true) == "true",
                            "Hovering over a link inside the hardware underlay did not fire DOM mousemove or CSS :hover.",
                            cancellationToken).ConfigureAwait(true);

                        await WaitForAsync(
                            () => Send(cursorCls, Selector("currentCursor")) == handCursor,
                            "Hovering over a link inside the hardware underlay did not update NSCursor to pointingHandCursor.",
                            cancellationToken).ConfigureAwait(true);

                        var moveOutside = CreateMouseEvent(
                            nsEventCls,
                            Selector("mouseEventWithType:location:modifierFlags:timestamp:windowNumber:context:eventNumber:clickCount:pressure:"),
                            5,
                            new NativePoint(2, 2),
                            0,
                            0,
                            winNum,
                            IntPtr.Zero,
                            4,
                            0,
                            0.0f);
                        PostEvent(nsApp, Selector("postEvent:atStart:"), moveOutside, 0);

                        await WaitForAsync(
                            async () => await webView.ExecuteScriptAsync(
                                "document.getElementById('__nwv_probe_link')?.matches(':hover') === false",
                                cancellationToken).ConfigureAwait(true) == "true",
                            "Moving the pointer off the hardware underlay did not clear CSS :hover.",
                            cancellationToken).ConfigureAwait(true);
                    }
                    finally
                    {
                        await webView.ExecuteScriptAsync(
                            "document.getElementById('__nwv_probe_input')?.remove(); document.getElementById('__nwv_probe_link')?.remove(); delete window.__nwvProbeClicks; delete window.__nwvProbeMoves;",
                            cancellationToken).ConfigureAwait(true);
                    }
                }

                var underlay = Send(browser.Handle, Selector("superview"));
                var previousUpdateCount = webView.RenderStatistics.CompositedSurfaceUpdateCount;
                parent.IsEnabled = false;
                parent.Effect = new BlurEffect { Radius = 4 };
                if (parent.Effect is not null)
                    throw new InvalidOperationException("The blur hid the underlay before the first snapshot was ready.");

                await WaitForAsync(() => webView.RenderStatistics.CompositedSurfaceUpdateCount > previousUpdateCount && parent.Effect is not null,
                    "Opening the blur did not present a snapshot and restore the effect.", cancellationToken);

                if (Send(browser.Handle, Selector("superview")) != underlay ||
                    await webView.ExecuteScriptAsync("document.visibilityState === 'visible'", cancellationToken) != "true")
                {
                    throw new InvalidOperationException("Opening the blur hid the browser from WebKit and paused its animations.");
                }

                if (HitTestCenter(webView, topLevel, owner) != owner.NSView)
                    throw new InvalidOperationException("The browser under the blur intercepted AppKit input.");

                parent.Effect = originalEffect;
                parent.IsEnabled = originalEnabled;
            }

            // An explicit rate limit selects snapshot composition on macOS.
            webView.CompositedFrameRateLimit = 30;
            webView.RenderMode = NativeWebViewRenderMode.Composited;
            await WaitForAsync(() => IsDescendantOf(HitTestCenter(webView, topLevel, owner), browser.Handle),
                "The enabled snapshot view did not receive AppKit hit tests.", cancellationToken);
            if (SendBool(owner.NSWindow, Selector("makeFirstResponder:"), browser.Handle) == 0)
                throw new InvalidOperationException("Could not give the browser native focus before disabling it.");

            parent.IsEnabled = false;
            await WaitForAsync(() =>
                    HitTestCenter(webView, topLevel, owner) == owner.NSView &&
                    Send(owner.NSWindow, Selector("firstResponder")) == owner.NSView,
                "The disabled snapshot view still intercepted mouse input or owned native focus.", cancellationToken);

            webView.CompositedFrameRateLimit = null;
            await WaitForAsync(() =>
                    (!hasHardwareUnderlay ||
                     (Send(owner.NSWindow, Selector("occlusionState")).ToInt64() & 2) == 0 ||
                     Send(browser.Handle, Selector("superview")) != attachment) &&
                    HitTestCenter(webView, topLevel, owner) == owner.NSView,
                "The disabled view intercepted AppKit hit tests after allowing a hardware underlay.", cancellationToken);
            webView.CompositedFrameRateLimit = 30;
            var originalWidth = webView.Bounds.Width;
            parent.Margin = new Thickness(originalMargin.Left + 24, originalMargin.Top, originalMargin.Right, originalMargin.Bottom);
            await WaitForAsync(() => webView.Bounds.Width < originalWidth && HitTestCenter(webView, topLevel, owner) == owner.NSView,
                "Resizing the disabled view did not preserve AppKit hit-test passthrough.", cancellationToken);

            var frame = await webView.CaptureRenderFrameAsync(cancellationToken).ConfigureAwait(true);
            if (frame is null || frame.IsSynthetic)
                throw new InvalidOperationException("The disabled WebView did not capture a native render frame.");

            parent.IsEnabled = true;
            await WaitForAsync(() => IsDescendantOf(HitTestCenter(webView, topLevel, owner), browser.Handle),
                "The snapshot view did not resume native hit testing after being re-enabled.", cancellationToken);

            parent.Effect = new BlurEffect { Radius = 4 };
            webView.CompositedFrameRateLimit = null;
            await Task.Delay(350, cancellationToken).ConfigureAwait(true);
            if (Send(browser.Handle, Selector("superview")) != attachment)
                throw new InvalidOperationException("Hardware underlay resumed before the ancestor effect was removed.");

            parent.Effect = originalEffect;
            await Task.Delay(350, cancellationToken).ConfigureAwait(true);
            if ((Send(owner.NSWindow, Selector("occlusionState")).ToInt64() & 2) == 0)
            {
                if (Send(browser.Handle, Selector("superview")) != attachment)
                    throw new InvalidOperationException("Hardware underlay resumed while the window was fully occluded.");
            }
            else if (hasHardwareUnderlay)
            {
                await WaitForAsync(() => Send(browser.Handle, Selector("superview")) != attachment,
                    "Hardware underlay did not resume after clearing the effect on a visible window.", cancellationToken);
            }
        }
        finally
        {
            parent.Effect = originalEffect;
            parent.IsEnabled = originalEnabled;
            parent.Margin = originalMargin;
            webView.RenderMode = originalMode;
            webView.CompositedFrameRateLimit = originalRateLimit;
        }
    }

    private static IntPtr HitTestCenter(WebViewControl webView, TopLevel topLevel, IMacOSTopLevelPlatformHandle owner)
    {
        if (webView.TranslatePoint(new Point(webView.Bounds.Width / 2, webView.Bounds.Height / 2), topLevel) is not { } point)
            return IntPtr.Zero;

        var content = Send(owner.NSWindow, Selector("contentView"));
        var superview = Send(content, Selector("superview"));
        var y = SendBool(owner.NSView, Selector("isFlipped")) != 0 ? point.Y : topLevel.ClientSize.Height - point.Y;
        var nativePoint = ConvertPoint(owner.NSView, Selector("convertPoint:toView:"), new NativePoint(point.X, y), superview);
        return HitTest(content, Selector("hitTest:"), nativePoint);
    }

    private static bool IsDescendantOf(IntPtr view, IntPtr ancestor)
    {
        for (; view != IntPtr.Zero; view = Send(view, Selector("superview")))
            if (view == ancestor)
                return true;
        return false;
    }

    private static async Task WaitForAsync(Func<bool> condition, string error, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 40; attempt++)
        {
            await Task.Delay(50, cancellationToken).ConfigureAwait(true);
            if (condition())
                return;
        }
        throw new InvalidOperationException(error);
    }

    private static async Task WaitForAsync(Func<Task<bool>> condition, string error, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 40; attempt++)
        {
            await Task.Delay(50, cancellationToken).ConfigureAwait(true);
            if (await condition().ConfigureAwait(true))
                return;
        }
        throw new InvalidOperationException(error);
    }

    private static IntPtr CreateNSString(string value)
    {
        var alloc = Send(GetClass("NSString"), Selector("alloc"));
        return InitWithUtf8(alloc, Selector("initWithUTF8String:"), value);
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct NativePoint(double X, double Y);

    private static NativePoint GetCenterInWindow(WebViewControl webView, TopLevel topLevel, IMacOSTopLevelPlatformHandle owner)
    {
        var point = webView.TranslatePoint(new Point(webView.Bounds.Width / 2, webView.Bounds.Height / 2), topLevel)!.Value;
        var y = SendBool(owner.NSView, Selector("isFlipped")) != 0 ? point.Y : topLevel.ClientSize.Height - point.Y;
        return ConvertPoint(owner.NSView, Selector("convertPoint:toView:"), new NativePoint(point.X, y), IntPtr.Zero);
    }

    [DllImport(ObjectiveC, EntryPoint = "objc_getClass")]
    private static extern IntPtr GetClass(string name);

    [DllImport(ObjectiveC, EntryPoint = "objc_msgSend")]
    private static extern nint SendNInt(IntPtr receiver, IntPtr selector);

    [DllImport(ObjectiveC, EntryPoint = "objc_msgSend")]
    private static extern void SendVoid(IntPtr receiver, IntPtr selector);

    [DllImport(ObjectiveC, EntryPoint = "objc_msgSend")]
    private static extern IntPtr CreateMouseEvent(
        IntPtr receiver,
        IntPtr selector,
        nuint type,
        NativePoint location,
        nuint modifierFlags,
        double timestamp,
        nint windowNumber,
        IntPtr context,
        nint eventNumber,
        nint clickCount,
        float pressure);

    [DllImport(ObjectiveC, EntryPoint = "sel_registerName")]
    private static extern IntPtr Selector(string name);

    [DllImport(ObjectiveC, EntryPoint = "objc_msgSend")]
    private static extern IntPtr Send(IntPtr receiver, IntPtr selector);

    [DllImport(ObjectiveC, EntryPoint = "objc_msgSend")]
    private static extern byte SendBool(IntPtr receiver, IntPtr selector);

    [DllImport(ObjectiveC, EntryPoint = "objc_msgSend")]
    private static extern byte SendBool(IntPtr receiver, IntPtr selector, IntPtr value);

    [DllImport(ObjectiveC, EntryPoint = "objc_msgSend")]
    private static extern NativePoint ConvertPoint(IntPtr receiver, IntPtr selector, NativePoint point, IntPtr view);

    [DllImport(ObjectiveC, EntryPoint = "objc_msgSend")]
    private static extern IntPtr InitWithUtf8(IntPtr receiver, IntPtr selector, [MarshalAs(UnmanagedType.LPUTF8Str)] string value);

    [DllImport(ObjectiveC, EntryPoint = "objc_msgSend")]
    private static extern void PostEvent(IntPtr receiver, IntPtr selector, IntPtr ev, byte atStart);

    [DllImport(ObjectiveC, EntryPoint = "objc_msgSend")]
    private static extern IntPtr CreateKeyEvent(
        IntPtr receiver,
        IntPtr selector,
        nuint type,
        NativePoint location,
        nuint modifierFlags,
        double timestamp,
        nint windowNumber,
        IntPtr context,
        IntPtr characters,
        IntPtr charactersIgnoringModifiers,
        byte isARepeat,
        ushort keyCode);

    [DllImport(ObjectiveC, EntryPoint = "objc_msgSend")]
    private static extern IntPtr HitTest(IntPtr receiver, IntPtr selector, NativePoint point);
}
