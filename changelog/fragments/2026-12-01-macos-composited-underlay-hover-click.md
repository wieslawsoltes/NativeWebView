[Fixed] Restored mouse clicks, focus, keyboard typing, hover (`:hover` / DOM `mousemove`), and native `NSCursor` updates in macOS hardware-underlay composited mode by routing pointer events through `WindowEventRouter` and forwarding `mouseEntered:`/`mouseMoved:`/`mouseExited:` to `WKWebView`'s `NSTrackingArea` owners via public AppKit APIs.
[Packaging] Bumped NativeWebView packages to 12.2.0.4.
